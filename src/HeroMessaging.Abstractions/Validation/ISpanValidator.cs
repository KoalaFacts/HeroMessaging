namespace HeroMessaging.Abstractions.Validation;

/// <summary>
/// Zero-allocation synchronous validator contract compatible with <c>ref struct</c> validators on .NET 9+.
/// </summary>
/// <typeparam name="T">The contravariant message type to validate.</typeparam>
public interface ISpanValidator<in T>
{
    /// <summary>
    /// Gets the maximum number of validation errors this validator can emit.
    /// </summary>
    int MaxErrors { get; }

    /// <summary>
    /// Validates <paramref name="message"/> and writes any error descriptions into <paramref name="errors"/>.
    /// </summary>
    /// <param name="message">The message to validate.</param>
    /// <param name="errors">Caller-provided buffer receiving validation error strings.</param>
    /// <param name="errorCount">The total number of errors detected (may exceed <paramref name="errors"/>.Length).</param>
    /// <returns><see langword="true"/> if validation succeeded with zero errors; otherwise <see langword="false"/>.</returns>
    bool Validate(T message, Span<string> errors, out int errorCount);
}
