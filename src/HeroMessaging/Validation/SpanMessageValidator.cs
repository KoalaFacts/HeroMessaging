#if NET9_0_OR_GREATER
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Validation;

namespace HeroMessaging.Validation;

/// <summary>
/// Zero-allocation message validator implemented as a <c>ref struct</c> using C# 13 <c>ref struct</c> interfaces.
/// </summary>
/// <typeparam name="T">The message type to validate.</typeparam>
public readonly ref struct SpanMessageValidator<T> : ISpanValidator<T> where T : IMessage
{
    private readonly bool _requireMessageId;
    private readonly bool _requireCorrelationId;
    private readonly int _maxContentLength;

    /// <summary>
    /// Initializes a new instance of the <see cref="SpanMessageValidator{T}"/> struct.
    /// </summary>
    /// <param name="requireMessageId">Whether <see cref="IMessage.MessageId"/> must be non-empty.</param>
    /// <param name="requireCorrelationId">Whether <see cref="IMessage.CorrelationId"/> must be non-empty.</param>
    /// <param name="maxContentLength">Maximum allowed length when validating string-based messages.</param>
    public SpanMessageValidator(
        bool requireMessageId = true,
        bool requireCorrelationId = false,
        int maxContentLength = 1_000_000)
    {
        _requireMessageId = requireMessageId;
        _requireCorrelationId = requireCorrelationId;
        _maxContentLength = maxContentLength;
    }

    /// <inheritdoc />
    public int MaxErrors => 3;

    /// <inheritdoc />
    public bool Validate(T message, Span<string> errors, out int errorCount)
    {
        errorCount = 0;

        if (message is null)
        {
            if (errors.Length > 0)
            {
                errors[0] = "Message cannot be null";
            }

            errorCount = 1;
            return false;
        }

        if (_requireMessageId && message.MessageId == Guid.Empty)
        {
            if (errorCount < errors.Length)
            {
                errors[errorCount] = "MessageId is required";
            }

            errorCount++;
        }

        if (_requireCorrelationId && string.IsNullOrWhiteSpace(message.CorrelationId))
        {
            if (errorCount < errors.Length)
            {
                errors[errorCount] = "CorrelationId is required";
            }

            errorCount++;
        }

        if (message is IMessage<string> stringMessage)
        {
            var content = stringMessage.ToString();
            if (content is not null && content.Length > _maxContentLength)
            {
                if (errorCount < errors.Length)
                {
                    errors[errorCount] = $"Message content exceeds maximum length of {_maxContentLength}";
                }

                errorCount++;
            }
        }

        return errorCount == 0;
    }
}

/// <summary>
/// Composite zero-allocation validator chaining two validators via C# 13 <c>allows ref struct</c> generics.
/// </summary>
/// <typeparam name="T">The message type to validate.</typeparam>
/// <typeparam name="TFirst">The first validator type (may be a <c>ref struct</c>).</typeparam>
/// <typeparam name="TSecond">The second validator type (may be a <c>ref struct</c>).</typeparam>
public readonly ref struct CompositeSpanValidator<T, TFirst, TSecond> : ISpanValidator<T>
    where T : IMessage
    where TFirst : ISpanValidator<T>, allows ref struct
    where TSecond : ISpanValidator<T>, allows ref struct
{
    private readonly TFirst _first;
    private readonly TSecond _second;

    /// <summary>
    /// Initializes a new instance of the <see cref="CompositeSpanValidator{T, TFirst, TSecond}"/> struct.
    /// </summary>
    /// <param name="first">The first validator to run.</param>
    /// <param name="second">The second validator to run.</param>
    public CompositeSpanValidator(TFirst first, TSecond second)
    {
        _first = first;
        _second = second;
    }

    /// <inheritdoc />
    public int MaxErrors => _first.MaxErrors + _second.MaxErrors;

    /// <inheritdoc />
    public bool Validate(T message, Span<string> errors, out int errorCount)
    {
        _first.Validate(message, errors, out var rawFirstCount);
        var firstCount = Math.Max(0, rawFirstCount);
        var secondOffset = Math.Min(firstCount, errors.Length);
        var remaining = errors[secondOffset..];
        _second.Validate(message, remaining, out var rawSecondCount);
        var secondCount = Math.Max(0, rawSecondCount);
        errorCount = firstCount + secondCount;
        return errorCount == 0;
    }
}

/// <summary>
/// Helper methods for invoking <c>ref struct</c> validators without boxing via <c>allows ref struct</c>.
/// </summary>
public static class SpanValidatorRunner
{
    /// <summary>
    /// Invokes <paramref name="validator"/> against <paramref name="message"/> with zero boxing allocations.
    /// </summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <typeparam name="TValidator">The validator type (may be a <c>ref struct</c>).</typeparam>
    /// <param name="message">The message to validate.</param>
    /// <param name="validator">The validator instance.</param>
    /// <param name="errors">Caller-provided error buffer.</param>
    /// <param name="errorCount">The number of errors detected.</param>
    /// <returns><see langword="true"/> if valid; otherwise <see langword="false"/>.</returns>
    public static bool Validate<TMessage, TValidator>(
        TMessage message,
        scoped ref TValidator validator,
        Span<string> errors,
        out int errorCount)
        where TValidator : ISpanValidator<TMessage>, allows ref struct
        => validator.Validate(message, errors, out errorCount);
}
#endif
