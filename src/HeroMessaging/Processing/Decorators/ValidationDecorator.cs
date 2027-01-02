using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Processing;
using HeroMessaging.Abstractions.Validation;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Processing.Decorators;

/// <summary>
/// Decorator that validates messages before processing
/// </summary>
public class ValidationDecorator(
    IMessageProcessor inner,
    IMessageValidator validator,
    ILogger<ValidationDecorator> logger) : MessageProcessorDecorator(inner)
{
    private readonly IMessageValidator _validator = validator;
    private readonly ILogger<ValidationDecorator> _logger = logger;
    /// <summary>
    /// Executes process async.
    /// </summary>

    public override ValueTask<ProcessingResult> ProcessAsync(IMessage message, ProcessingContext context, CancellationToken cancellationToken = default)
    {
        var validationTask = _validator.ValidateAsync(message, cancellationToken);
        if (validationTask.IsCompletedSuccessfully)
        {
            var validationResult = validationTask.Result;
            if (!validationResult.IsValid)
            {
                return new ValueTask<ProcessingResult>(HandleValidationFailure(message, validationResult));
            }

            return _inner.ProcessAsync(message, context, cancellationToken);
        }

        return CompleteValidationAsync(validationTask, message, context, cancellationToken);
    }

    private async ValueTask<ProcessingResult> CompleteValidationAsync(
        ValueTask<ValidationResult> validationTask,
        IMessage message,
        ProcessingContext context,
        CancellationToken cancellationToken)
    {
        var validationResult = await validationTask.ConfigureAwait(false);
        if (!validationResult.IsValid)
        {
            return HandleValidationFailure(message, validationResult);
        }

        return await _inner.ProcessAsync(message, context, cancellationToken).ConfigureAwait(false);
    }

    private ProcessingResult HandleValidationFailure(IMessage message, ValidationResult validationResult)
    {
        var joinedErrors = string.Join(", ", validationResult.Errors);
        _logger.LogWarning("Message {MessageId} failed validation: {Errors}",
            message.MessageId, joinedErrors);

        return ProcessingResult.Failed(
            new ValidationException(validationResult.Errors),
            $"Validation failed: {joinedErrors}");
    }
}
/// <summary>
/// Represents the composite validator type.
/// </summary>

public class CompositeValidator : IMessageValidator
{
    private readonly List<IMessageValidator> _validators = [];
    /// <summary>
    /// Initializes a new instance of the <see cref="CompositeValidator"/> class.
    /// </summary>

    public CompositeValidator(params IMessageValidator[] validators)
    {
        _validators.AddRange(validators);
    }
    /// <summary>
    /// Executes validate async.
    /// </summary>

    public ValueTask<ValidationResult> ValidateAsync(IMessage message, CancellationToken cancellationToken = default)
    {
        List<string>? errors = null;

        for (var i = 0; i < _validators.Count; i++)
        {
            var task = _validators[i].ValidateAsync(message, cancellationToken);
            if (!task.IsCompletedSuccessfully)
            {
                return ValidateSlowAsync(message, i, task, errors, cancellationToken);
            }

            var result = task.Result;
            if (!result.IsValid)
            {
                (errors ??= []).AddRange(result.Errors);
            }
        }

        return new ValueTask<ValidationResult>(
            errors is null
                ? ValidationResult.Success()
                : ValidationResult.Failure([.. errors]));
    }

    private async ValueTask<ValidationResult> ValidateSlowAsync(
        IMessage message,
        int index,
        ValueTask<ValidationResult> pending,
        List<string>? errors,
        CancellationToken cancellationToken)
    {
        var currentResult = await pending.ConfigureAwait(false);
        if (!currentResult.IsValid)
        {
            (errors ??= []).AddRange(currentResult.Errors);
        }

        for (var i = index + 1; i < _validators.Count; i++)
        {
            var result = await _validators[i].ValidateAsync(message, cancellationToken).ConfigureAwait(false);
            if (!result.IsValid)
            {
                (errors ??= []).AddRange(result.Errors);
            }
        }

        return errors is null
            ? ValidationResult.Success()
            : ValidationResult.Failure([.. errors]);
    }
}
