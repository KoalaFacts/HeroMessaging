using System.Collections.Concurrent;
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
    private delegate void RequiredPropertiesCheck(IMessage message, ref List<string>? errors);

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> RequiredPropertiesCache = new();
    private readonly RequiredPropertiesCheck _validateRequiredProperties;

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
        List<string>? errors = null;

        // Check MessageId
        if (message.MessageId == Guid.Empty)
        {
            (errors ??= []).Add("MessageId is required and cannot be empty");
        }

        // Check Timestamp
        if (message.Timestamp == default)
        {
            (errors ??= []).Add("Timestamp is required and cannot be default");
        }

        // Check for properties marked with Required attribute (if any)
        _validateRequiredProperties(message, ref errors);

        return CompatibilityHelpers.FromResult(errors is not null
            ? ValidationResult.Failure(errors.ToArray())
            : ValidationResult.Success());
    }

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("RequiredFieldsValidator inspects [Required] properties via reflection. Use SpanMessageValidator<T> for NativeAOT.")]
#endif
    private static void ValidateRequiredProperties(IMessage message, ref List<string>? errors)
    {
        var type = message.GetType();
        if (!RequiredPropertiesCache.TryGetValue(type, out var requiredProperties))
        {
            requiredProperties = GetRequiredProperties(type);
            RequiredPropertiesCache.TryAdd(type, requiredProperties);
        }

        for (var i = 0; i < requiredProperties.Length; i++)
        {
            var property = requiredProperties[i];
            var value = property.GetValue(message);
            if (value == null || (value is string str && string.IsNullOrWhiteSpace(str)))
            {
                (errors ??= []).Add($"Property '{property.Name}' is required but was not provided");
            }
        }
    }

#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("RequiredFieldsValidator inspects [Required] properties via reflection. Use SpanMessageValidator<T> for NativeAOT.")]
#endif
    private static PropertyInfo[] GetRequiredProperties(Type type)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        List<PropertyInfo>? required = null;
        for (var i = 0; i < properties.Length; i++)
        {
            if (properties[i].GetCustomAttribute<RequiredAttribute>() != null)
            {
                (required ??= []).Add(properties[i]);
            }
        }

        return required is null ? [] : [.. required];
    }
}

/// <summary>
/// Attribute to mark properties as required for validation
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class RequiredAttribute : Attribute
{
}
