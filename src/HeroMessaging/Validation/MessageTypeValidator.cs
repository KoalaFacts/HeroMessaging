using HeroMessaging.Abstractions.Commands;
using HeroMessaging.Abstractions.Events;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Queries;
using HeroMessaging.Abstractions.Validation;
using HeroMessaging.Utilities;

namespace HeroMessaging.Validation;

/// <summary>
/// Validates that messages implement the correct interfaces based on their type
/// </summary>
public class MessageTypeValidator : IMessageValidator
{
    private readonly HashSet<Type> _allowedTypes;
    /// <summary>
    /// Initializes a new instance of the <see cref="MessageTypeValidator"/> class.
    /// </summary>

    public MessageTypeValidator(params IEnumerable<Type> allowedTypes)
    {
        _allowedTypes = allowedTypes?.Any() == true
            ? [.. allowedTypes]
            : [typeof(ICommand), typeof(IEvent)];
    }
    /// <summary>
    /// Executes validate async.
    /// </summary>

    public ValueTask<ValidationResult> ValidateAsync(IMessage message, CancellationToken cancellationToken = default)
    {
        var messageType = message.GetType();
        var isValid = false;

        foreach (var allowedType in _allowedTypes)
        {
            if (!allowedType.IsGenericTypeDefinition)
            {
                if (allowedType.IsAssignableFrom(messageType))
                {
                    isValid = true;
                    break;
                }
            }
            else if (allowedType == typeof(IQuery<>))
            {
                if (message is IQuery)
                {
                    isValid = true;
                    break;
                }
            }
            else if (allowedType == typeof(ICommand<>))
            {
                if (message is ICommand and IResponseMessage)
                {
                    isValid = true;
                    break;
                }
            }
            else if (allowedType == typeof(IMessage<>))
            {
                if (message is IResponseMessage)
                {
                    isValid = true;
                    break;
                }
            }
        }

        if (!isValid)
        {
            var allowedTypeNames = string.Join(", ", _allowedTypes.Select(t => t.Name));
            return CompatibilityHelpers.FromResult(ValidationResult.Failure(
                $"Message type '{messageType.Name}' does not implement any of the allowed interfaces: {allowedTypeNames}"));
        }

        return CompatibilityHelpers.FromResult(ValidationResult.Success());
    }
}
