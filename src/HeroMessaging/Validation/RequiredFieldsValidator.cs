#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Reflection;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Validation;
using HeroMessaging.Utilities;

namespace HeroMessaging.Validation;

/// <summary>
/// Validates that required fields in a message are populated
/// </summary>
public class RequiredFieldsValidator : IMessageValidator
{
    private readonly Action<IMessage, List<string>> _validateRequiredProperties;

    /// <summary>
    /// Initializes a new instance of the <see cref="RequiredFieldsValidator"/> class.
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("RequiredFieldsValidator inspects [Required] properties via reflection. Use SpanMessageValidator<T> for NativeAOT.")]
#endif
    public RequiredFieldsValidator()
    {
        _validateRequiredProperties = ValidateRequiredProperties;
    }

    /// <summary>
    /// Executes validate async.
    /// </summary>
    public ValueTask<ValidationResult> ValidateAsync(IMessage message, CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();

        // Check MessageId
        if (message.MessageId == Guid.Empty)
        {
            errors.Add("MessageId is required and cannot be empty");
        }

        // Check Timestamp
        if (message.Timestamp == default)
        {
            errors.Add("Timestamp is required and cannot be default");
        }

        // Check for properties marked with Required attribute (if any)
        _validateRequiredProperties(message, errors);

        return CompatibilityHelpers.FromResult(errors.Count > 0
            ? ValidationResult.Failure(errors.ToArray())
            : ValidationResult.Success());
    }

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("RequiredFieldsValidator inspects [Required] properties via reflection. Use SpanMessageValidator<T> for NativeAOT.")]
#endif
    private static void ValidateRequiredProperties(IMessage message, List<string> errors)
    {
        var type = message.GetType();
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var property in properties)
        {
            var requiredAttr = property.GetCustomAttribute<RequiredAttribute>();
            if (requiredAttr != null)
            {
                var value = property.GetValue(message);
                if (value == null || (value is string str && string.IsNullOrWhiteSpace(str)))
                {
                    errors.Add($"Property '{property.Name}' is required but was not provided");
                }
            }
        }
    }
}

/// <summary>
/// Attribute to mark properties as required for validation
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class RequiredAttribute : Attribute
{
}
