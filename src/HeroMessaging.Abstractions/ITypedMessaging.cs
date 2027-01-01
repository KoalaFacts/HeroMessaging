using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Queries;

namespace HeroMessaging.Abstractions;

/// <summary>
/// Optional capability interface for command senders that support compile-time monomorphic generic dispatch.
/// </summary>
public interface ITypedCommandSender
{
    /// <summary>
    /// Sends a fire-and-forget command using the compile-time command type to avoid dynamic lookup and boxing.
    /// </summary>
    /// <typeparam name="TCommand">The compile-time command type.</typeparam>
    /// <param name="command">The command to send.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SendCommandAsync<TCommand>(TCommand command, CancellationToken cancellationToken = default)
        where TCommand : ICommand;

    /// <summary>
    /// Sends a command with a response using the compile-time command and response types to avoid dynamic lookup and boxing.
    /// </summary>
    /// <typeparam name="TCommand">The compile-time command type.</typeparam>
    /// <typeparam name="TResponse">The response type expected from the handler.</typeparam>
    /// <param name="command">The command to send.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The response from the command handler.</returns>
    Task<TResponse> SendCommandAsync<TCommand, TResponse>(TCommand command, CancellationToken cancellationToken = default)
        where TCommand : ICommand<TResponse>;
}

/// <summary>
/// Optional capability interface for query senders that support compile-time monomorphic generic dispatch.
/// </summary>
public interface ITypedQuerySender
{
    /// <summary>
    /// Sends a query using the compile-time query and response types to avoid dynamic lookup and boxing.
    /// </summary>
    /// <typeparam name="TQuery">The compile-time query type.</typeparam>
    /// <typeparam name="TResponse">The response type expected from the handler.</typeparam>
    /// <param name="query">The query to execute.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The response from the query handler.</returns>
    Task<TResponse> SendQueryAsync<TQuery, TResponse>(TQuery query, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResponse>;
}

/// <summary>
/// Extension methods that route command sends through compile-time monomorphic dispatch when supported.
/// </summary>
public static class ExtensionsToICommandSender
{
    /// <summary>
    /// Sends a fire-and-forget command using <see cref="ITypedCommandSender"/> when implemented by <paramref name="sender"/>,
    /// falling back to <see cref="ICommandSender.SendAsync(ICommand, CancellationToken)"/> otherwise.
    /// </summary>
    /// <typeparam name="TCommand">The compile-time command type.</typeparam>
    /// <param name="sender">The command sender.</param>
    /// <param name="command">The command to send.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static Task SendCommandAsync<TCommand>(
        this ICommandSender sender,
        TCommand command,
        CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        if (sender is null)
        {
            throw new ArgumentNullException(nameof(sender));
        }

        return sender is ITypedCommandSender typed
            ? typed.SendCommandAsync(command, cancellationToken)
            : sender.SendAsync(command, cancellationToken);
    }

    /// <summary>
    /// Sends a command with a response using <see cref="ITypedCommandSender"/> when implemented by <paramref name="sender"/>,
    /// falling back to <see cref="ICommandSender.SendAsync{TResponse}(ICommand{TResponse}, CancellationToken)"/> otherwise.
    /// </summary>
    /// <typeparam name="TCommand">The compile-time command type.</typeparam>
    /// <typeparam name="TResponse">The response type expected from the handler.</typeparam>
    /// <param name="sender">The command sender.</param>
    /// <param name="command">The command to send.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The response from the command handler.</returns>
    public static Task<TResponse> SendCommandAsync<TCommand, TResponse>(
        this ICommandSender sender,
        TCommand command,
        CancellationToken cancellationToken = default)
        where TCommand : ICommand<TResponse>
    {
        if (sender is null)
        {
            throw new ArgumentNullException(nameof(sender));
        }

        return sender is ITypedCommandSender typed
            ? typed.SendCommandAsync<TCommand, TResponse>(command, cancellationToken)
            : sender.SendAsync(command, cancellationToken);
    }
}

/// <summary>
/// Extension methods that route query sends through compile-time monomorphic dispatch when supported.
/// </summary>
public static class ExtensionsToIQuerySender
{
    /// <summary>
    /// Sends a query using <see cref="ITypedQuerySender"/> when implemented by <paramref name="sender"/>,
    /// falling back to <see cref="IQuerySender.SendAsync{TResponse}(IQuery{TResponse}, CancellationToken)"/> otherwise.
    /// </summary>
    /// <typeparam name="TQuery">The compile-time query type.</typeparam>
    /// <typeparam name="TResponse">The response type expected from the handler.</typeparam>
    /// <param name="sender">The query sender.</param>
    /// <param name="query">The query to execute.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The response from the query handler.</returns>
    public static Task<TResponse> SendQueryAsync<TQuery, TResponse>(
        this IQuerySender sender,
        TQuery query,
        CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResponse>
    {
        if (sender is null)
        {
            throw new ArgumentNullException(nameof(sender));
        }

        return sender is ITypedQuerySender typed
            ? typed.SendQueryAsync<TQuery, TResponse>(query, cancellationToken)
            : sender.SendAsync(query, cancellationToken);
    }
}
