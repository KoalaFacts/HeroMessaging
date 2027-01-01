// Copyright (c) HeroMessaging Contributors. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text;

namespace HeroMessaging.SourceGenerators;

/// <summary>
/// Generates extension methods to auto-register all handlers in an assembly.
/// </summary>
[Generator]
public class HandlerRegistrationGenerator : IIncrementalGenerator
{
    /// <summary>
    /// Executes initialize.
    /// </summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Find all handler types in the compilation
        var handlers = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => IsCandidateNode(node),
                transform: static (ctx, _) => GetHandlerInfo(ctx))
            .Where(static info => info is not null)
            .Collect();

        // Generate registration extension method
        context.RegisterSourceOutput(handlers, static (spc, handlerInfos) =>
        {
            if (!handlerInfos.Any()) return;

            var source = GenerateRegistrationExtensions(handlerInfos);
            spc.AddSource("HandlerRegistrationExtensions.g.cs", SourceText.From(source, Encoding.UTF8));
        });
    }

    private static bool IsCandidateNode(SyntaxNode node)
    {
        return node is ClassDeclarationSyntax classDecl &&
               !classDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.AbstractKeyword)) &&
               classDecl.BaseList is not null;
    }

    private static bool HasOpenGenericContainingType(INamedTypeSymbol symbol)
    {
        for (var parent = symbol.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            if (parent.TypeParameters.Length > 0) return true;
        }
        return false;
    }

    private static bool IsAccessibleToGeneratedExtension(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.IsFileLocal) return false;

            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                return false;
        }
        return true;
    }

    private static bool IsAccessibleType(ITypeSymbol type)
    {
        return type switch
        {
            IArrayTypeSymbol arrayType => IsAccessibleType(arrayType.ElementType),
            INamedTypeSymbol namedType => IsAccessibleToGeneratedExtension(namedType) && namedType.TypeArguments.All(IsAccessibleType),
            IPointerTypeSymbol pointerType => IsAccessibleType(pointerType.PointedAtType),
            _ => true
        };
    }

    private static bool IsPublicType(ITypeSymbol type)
    {
        return type switch
        {
            IArrayTypeSymbol arrayType => IsPublicType(arrayType.ElementType),
            INamedTypeSymbol namedType => IsPublicNamedType(namedType) && namedType.TypeArguments.All(IsPublicType),
            IPointerTypeSymbol pointerType => IsPublicType(pointerType.PointedAtType),
            _ => true
        };
    }

    private static bool IsPublicNamedType(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.IsFileLocal || current.DeclaredAccessibility != Accessibility.Public)
                return false;
        }
        return true;
    }

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static HandlerInfo? GetHandlerInfo(GeneratorSyntaxContext context)
    {
        var classDecl = (ClassDeclarationSyntax)context.Node;
        var symbol = context.SemanticModel.GetDeclaredSymbol(classDecl);

        if (symbol is null || symbol.IsAbstract || symbol.TypeParameters.Length > 0 || HasOpenGenericContainingType(symbol) || !IsAccessibleToGeneratedExtension(symbol)) return null;

        // Check if implements any handler interface
        var handlerInterfaces = symbol.AllInterfaces
            .Where(i => i.Name.EndsWith("Handler") && (i.ContainingNamespace?.ToDisplayString().StartsWith("HeroMessaging") ?? false))
            .ToList();

        if (!handlerInterfaces.Any()) return null;

        var supportsKeyedDi = context.SemanticModel.Compilation.GetTypeByMetadataName("Microsoft.Extensions.DependencyInjection.IKeyedServiceProvider") is not null;
        var supportsTypedCommandDispatch = context.SemanticModel.Compilation.GetTypeByMetadataName("HeroMessaging.Abstractions.ExtensionsToICommandSender") is not null;
        var supportsTypedQueryDispatch = context.SemanticModel.Compilation.GetTypeByMetadataName("HeroMessaging.Abstractions.ExtensionsToIQuerySender") is not null;

        return new HandlerInfo
        {
            TypeName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ClassName = symbol.Name,
            Namespace = symbol.ContainingNamespace.ToDisplayString(),
            Interfaces = [.. handlerInterfaces.Select(i => i.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))],
            Commands = !supportsKeyedDi
                ? []
                : [.. handlerInterfaces.Where(i => i.Name == "ICommandHandler" && i.Arity == 1 &&
                        i.ContainingNamespace.ToDisplayString() == "HeroMessaging.Abstractions.Handlers")
                    .Select(i => new CommandInfo
                    {
                        Interface = i.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        Command = i.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        CommandName = i.TypeArguments[0].Name,
                        CanGenerateTypedDispatch = supportsTypedCommandDispatch && IsAccessibleType(i.TypeArguments[0]),
                        IsPublicTypedDispatch = IsPublicType(i.TypeArguments[0])
                    })],
            ResponseCommands = !supportsKeyedDi
                ? []
                : [.. handlerInterfaces.Where(i => i.Name == "ICommandHandler" && i.Arity == 2 &&
                        i.ContainingNamespace.ToDisplayString() == "HeroMessaging.Abstractions.Handlers")
                    .Select(i => new ResponseCommandInfo
                    {
                        Interface = i.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        Command = i.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        CommandName = i.TypeArguments[0].Name,
                        Response = i.TypeArguments[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        CanGenerateTypedDispatch = supportsTypedCommandDispatch && IsAccessibleType(i.TypeArguments[0]) && IsAccessibleType(i.TypeArguments[1]),
                        IsPublicTypedDispatch = IsPublicType(i.TypeArguments[0]) && IsPublicType(i.TypeArguments[1])
                    })],
            Queries = !supportsKeyedDi
                ? []
                : [.. handlerInterfaces.Where(i => i.Name == "IQueryHandler" && i.Arity == 2 &&
                        i.ContainingNamespace.ToDisplayString() == "HeroMessaging.Abstractions.Handlers")
                    .Select(i => new QueryInfo
                    {
                        Interface = i.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        Query = i.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        QueryName = i.TypeArguments[0].Name,
                        Response = i.TypeArguments[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        CanGenerateTypedDispatch = supportsTypedQueryDispatch && IsAccessibleType(i.TypeArguments[0]) && IsAccessibleType(i.TypeArguments[1]),
                        IsPublicTypedDispatch = IsPublicType(i.TypeArguments[0]) && IsPublicType(i.TypeArguments[1])
                    })],
            Events = !supportsKeyedDi
                ? []
                : [.. handlerInterfaces.Where(i => i.Name == "IEventHandler" && i.Arity == 1 &&
                        i.ContainingNamespace.ToDisplayString() == "HeroMessaging.Abstractions.Handlers")
                    .Select(i => new EventInfo
                    {
                        Interface = i.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        Event = i.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                    })]
        };
    }

    private static string GenerateRegistrationExtensions(ImmutableArray<HandlerInfo?> handlerInfos)
    {
        var handlers = handlerInfos.Where(h => h is not null).ToList();
        if (!handlers.Any()) return string.Empty;

        // Group by namespace to determine best namespace for extension
        var commonNamespace = handlers
            .Select(h => h!.Namespace)
            .GroupBy(ns => ns)
            .OrderByDescending(g => g.Count())
            .First()
            .Key;

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        sb.AppendLine($"namespace {commonNamespace};");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Auto-generated handler registration extensions.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public static class GeneratedHandlerRegistrationExtensions");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>");
        sb.AppendLine($"    /// Registers all {handlers.Count} discovered handlers in this assembly.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    public static IServiceCollection AddGeneratedHandlers(this IServiceCollection services)");
        sb.AppendLine("    {");

        foreach (var handler in handlers)
        {
            if (handler is null) continue;

            foreach (var interfaceType in handler.Interfaces)
            {
                sb.AppendLine($"        services.AddTransient(typeof({interfaceType}), typeof({handler.TypeName}));");
            }

            foreach (var command in handler.Commands)
            {
                sb.AppendLine("        services.AddKeyedTransient<global::System.Tuple<object, global::System.Type, global::System.Func<object, object, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task>>>(");
                sb.AppendLine($"            (typeof(global::HeroMessaging.Abstractions.Handlers.ICommandHandler<>), typeof({command.Command})), static (provider, _) =>");
                sb.AppendLine("            {");
                sb.AppendLine($"                var handler = provider.GetService<{command.Interface}>() ?? throw new global::System.InvalidOperationException(\"No handler found for command type \" + typeof({command.Command}).Name);");
                sb.AppendLine("                return global::System.Tuple.Create<object, global::System.Type, global::System.Func<object, object, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task>>(");
                sb.AppendLine($"                    handler, typeof({command.Interface}), static (h, message, token) => (({command.Interface})h).HandleAsync(({command.Command})message, token));");
                sb.AppendLine("            });");
            }

            foreach (var command in handler.ResponseCommands)
            {
                sb.AppendLine($"        services.AddKeyedTransient<global::System.Tuple<object, global::System.Type, global::System.Func<object, object, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task<{command.Response}>>>>(");
                sb.AppendLine($"            (typeof(global::HeroMessaging.Abstractions.Handlers.ICommandHandler<,>), typeof({command.Command})), static (provider, _) =>");
                sb.AppendLine("            {");
                sb.AppendLine($"                var handler = provider.GetService<{command.Interface}>() ?? throw new global::System.InvalidOperationException(\"No handler found for command type \" + typeof({command.Command}).Name);");
                sb.AppendLine($"                return global::System.Tuple.Create<object, global::System.Type, global::System.Func<object, object, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task<{command.Response}>>>(");
                sb.AppendLine($"                    handler, typeof({command.Interface}), static (h, message, token) => (({command.Interface})h).HandleAsync(({command.Command})message, token));");
                sb.AppendLine("            });");
            }

            foreach (var query in handler.Queries)
            {
                sb.AppendLine($"        services.AddKeyedTransient<global::System.Func<object, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task<{query.Response}>>>(");
                sb.AppendLine($"            (typeof(global::HeroMessaging.Abstractions.Handlers.IQueryHandler<,>), typeof({query.Query})), static (provider, _) =>");
                sb.AppendLine("            {");
                sb.AppendLine($"                var handler = provider.GetService<{query.Interface}>() ?? throw new global::System.InvalidOperationException(\"No handler found for query type \" + typeof({query.Query}).Name);");
                sb.AppendLine($"                return (message, token) => handler.HandleAsync(({query.Query})message, token);");
                sb.AppendLine("            });");
            }
        }

        var registeredEvents = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            if (handler is null) continue;

            foreach (var evt in handler.Events)
            {
                if (!registeredEvents.Add(evt.Event)) continue;

                sb.AppendLine("        services.AddKeyedSingleton(");
                sb.AppendLine($"            (typeof(global::HeroMessaging.Abstractions.Handlers.IEventHandler<>), typeof({evt.Event})),");
                sb.AppendLine("            global::System.Tuple.Create<global::System.Func<global::System.IServiceProvider, global::System.Collections.Generic.IEnumerable<object>>, global::System.Type, global::System.Func<object, object, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task>>(");
                sb.AppendLine($"                static provider => provider.GetServices<{evt.Interface}>(),");
                sb.AppendLine($"                typeof({evt.Interface}),");
                sb.AppendLine($"                static (h, message, token) => (({evt.Interface})h).HandleAsync(({evt.Event})message, token)));");
            }
        }

        sb.AppendLine();
        sb.AppendLine("        return services;");
        sb.AppendLine("    }");

        var registeredResponseCommands = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            if (handler is null) continue;

            foreach (var command in handler.ResponseCommands)
            {
                if (!command.CanGenerateTypedDispatch || !registeredResponseCommands.Add(command.Command)) continue;

                var accessibility = command.IsPublicTypedDispatch ? "public" : "internal";
                sb.AppendLine();
                sb.AppendLine("    /// <summary>");
                sb.AppendLine($"    /// Dispatches <c>{EscapeXml(command.CommandName)}</c> using compile-time monomorphic generic dispatch.");
                sb.AppendLine("    /// </summary>");
                sb.AppendLine($"    {accessibility} static global::System.Threading.Tasks.Task<{command.Response}> DispatchAsync(");
                sb.AppendLine($"        this global::HeroMessaging.Abstractions.ICommandSender sender,");
                sb.AppendLine($"        {command.Command} command,");
                sb.AppendLine($"        global::System.Threading.CancellationToken cancellationToken = default)");
                sb.AppendLine($"        => global::HeroMessaging.Abstractions.ExtensionsToICommandSender.SendCommandAsync<{command.Command}, {command.Response}>(sender, command, cancellationToken);");
            }
        }

        var registeredVoidCommands = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            if (handler is null) continue;

            foreach (var command in handler.Commands)
            {
                if (!command.CanGenerateTypedDispatch ||
                    registeredResponseCommands.Contains(command.Command) ||
                    !registeredVoidCommands.Add(command.Command)) continue;

                var accessibility = command.IsPublicTypedDispatch ? "public" : "internal";
                sb.AppendLine();
                sb.AppendLine("    /// <summary>");
                sb.AppendLine($"    /// Dispatches <c>{EscapeXml(command.CommandName)}</c> using compile-time monomorphic generic dispatch.");
                sb.AppendLine("    /// </summary>");
                sb.AppendLine($"    {accessibility} static global::System.Threading.Tasks.Task DispatchAsync(");
                sb.AppendLine("        this global::HeroMessaging.Abstractions.ICommandSender sender,");
                sb.AppendLine($"        {command.Command} command,");
                sb.AppendLine("        global::System.Threading.CancellationToken cancellationToken = default)");
                sb.AppendLine($"        => global::HeroMessaging.Abstractions.ExtensionsToICommandSender.SendCommandAsync<{command.Command}>(sender, command, cancellationToken);");
            }
        }

        var registeredQueries = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var handler in handlers)
        {
            if (handler is null) continue;

            foreach (var query in handler.Queries)
            {
                if (!query.CanGenerateTypedDispatch || !registeredQueries.Add(query.Query)) continue;

                var accessibility = query.IsPublicTypedDispatch ? "public" : "internal";
                sb.AppendLine();
                sb.AppendLine("    /// <summary>");
                sb.AppendLine($"    /// Dispatches <c>{EscapeXml(query.QueryName)}</c> using compile-time monomorphic generic dispatch.");
                sb.AppendLine("    /// </summary>");
                sb.AppendLine($"    {accessibility} static global::System.Threading.Tasks.Task<{query.Response}> DispatchAsync(");
                sb.AppendLine("        this global::HeroMessaging.Abstractions.IQuerySender sender,");
                sb.AppendLine($"        {query.Query} query,");
                sb.AppendLine("        global::System.Threading.CancellationToken cancellationToken = default)");
                sb.AppendLine($"        => global::HeroMessaging.Abstractions.ExtensionsToIQuerySender.SendQueryAsync<{query.Query}, {query.Response}>(sender, query, cancellationToken);");
            }
        }

        sb.AppendLine("}");

        return sb.ToString();
    }

    private class HandlerInfo
    {
        public string TypeName { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public string Namespace { get; set; } = string.Empty;
        public string[] Interfaces { get; set; } = [];
        public CommandInfo[] Commands { get; set; } = [];
        public ResponseCommandInfo[] ResponseCommands { get; set; } = [];
        public QueryInfo[] Queries { get; set; } = [];
        public EventInfo[] Events { get; set; } = [];
    }

    private class EventInfo
    {
        public string Interface { get; set; } = string.Empty;
        public string Event { get; set; } = string.Empty;
    }

    private class CommandInfo
    {
        public string Interface { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string CommandName { get; set; } = string.Empty;
        public bool CanGenerateTypedDispatch { get; set; }
        public bool IsPublicTypedDispatch { get; set; }
    }

    private class ResponseCommandInfo
    {
        public string Interface { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string CommandName { get; set; } = string.Empty;
        public string Response { get; set; } = string.Empty;
        public bool CanGenerateTypedDispatch { get; set; }
        public bool IsPublicTypedDispatch { get; set; }
    }

    private class QueryInfo
    {
        public string Interface { get; set; } = string.Empty;
        public string Query { get; set; } = string.Empty;
        public string QueryName { get; set; } = string.Empty;
        public string Response { get; set; } = string.Empty;
        public bool CanGenerateTypedDispatch { get; set; }
        public bool IsPublicTypedDispatch { get; set; }
    }
}
