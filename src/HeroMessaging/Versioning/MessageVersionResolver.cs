using System.Collections.Concurrent;
#if NET6_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
using System.Reflection;
using HeroMessaging.Abstractions.Messages;
using HeroMessaging.Abstractions.Versioning;
using Microsoft.Extensions.Logging;

namespace HeroMessaging.Versioning;

/// <summary>
/// Resolves message versions from types and instances
/// </summary>
public class MessageVersionResolver(ILogger<MessageVersionResolver> logger) : IMessageVersionResolver
{
    private readonly ILogger<MessageVersionResolver> _logger = logger;
    private readonly ConcurrentDictionary<Type, MessageVersion> _typeVersionCache = new();
    private readonly ConcurrentDictionary<Type, MessageVersionInfo> _typeInfoCache = new();


    /// <summary>
    /// Gets the version of a message type
    /// </summary>
#if NET6_0_OR_GREATER
    public MessageVersion GetVersion([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type messageType)
#else
    public MessageVersion GetVersion(Type messageType)
#endif
    {
        if (_typeVersionCache.TryGetValue(messageType, out var cached))
        {
            return cached;
        }

        // Check for MessageVersionAttribute
        var versionAttribute = messageType.GetCustomAttribute<MessageVersionAttribute>();
        if (versionAttribute != null)
        {
            _logger.LogDebug("Found version {Version} for message type {MessageType} from attribute",
                versionAttribute.Version, messageType.Name);
            return _typeVersionCache.GetOrAdd(messageType, versionAttribute.Version);
        }

        // Check if the message implements IVersionedMessage
        if (typeof(IVersionedMessage).IsAssignableFrom(messageType))
        {
            try
            {
                // Try to create an instance to get the version
                var instance = Activator.CreateInstance(messageType);
                if (instance is IVersionedMessage versionedMessage)
                {
                    _logger.LogDebug("Found version {Version} for message type {MessageType} from instance",
                        versionedMessage.Version, messageType.Name);
                    return _typeVersionCache.GetOrAdd(messageType, versionedMessage.Version);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not create instance of {MessageType} to determine version", messageType.Name);
            }
        }

        // Default to version 1.0.0
        _logger.LogDebug("Using default version 1.0.0 for message type {MessageType}", messageType.Name);
        return _typeVersionCache.GetOrAdd(messageType, new MessageVersion(1, 0, 0));
    }

    /// <summary>
    /// Gets the version of a message instance
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Resolving message version from a runtime instance type uses reflection. Pass a statically typed message or implement IVersionedMessage.")]
#endif
    public MessageVersion GetVersion(IMessage message)
    {
        if (message is IVersionedMessage versionedMessage)
        {
            return versionedMessage.Version;
        }

        return GetVersion(message.GetType());
    }

    /// <summary>
    /// Gets comprehensive version information for a message type
    /// </summary>
#if NET6_0_OR_GREATER
    public MessageVersionInfo GetVersionInfo([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicProperties)] Type messageType)
#else
    public MessageVersionInfo GetVersionInfo(Type messageType)
#endif
    {
        if (_typeInfoCache.TryGetValue(messageType, out var cached))
        {
            return cached;
        }

        var version = GetVersion(messageType);
        var properties = AnalyzeProperties(messageType);

        var info = new MessageVersionInfo(
            messageType,
            version,
            GetMessageTypeName(messageType),
            properties.ToList().AsReadOnly()
        );
        return _typeInfoCache.GetOrAdd(messageType, info);
    }

    /// <summary>
    /// Validates that a message conforms to version constraints
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Validating message properties against version constraints uses reflection and is not compatible with NativeAOT.")]
#endif
    public MessageVersionValidationResult ValidateMessage(IMessage message, MessageVersion targetVersion)
    {
        var messageType = message.GetType();
        var versionInfo = GetVersionInfo(messageType);
        var errors = new List<string>();
        var warnings = new List<string>();

        // Check if message version is compatible with target version
        if (!versionInfo.Version.IsCompatibleWith(targetVersion))
        {
            errors.Add($"Message version {versionInfo.Version} is not compatible with target version {targetVersion}");
        }

        // Validate properties based on version constraints
        foreach (var propertyInfo in versionInfo.Properties)
        {
            var property = messageType.GetProperty(propertyInfo.Name);
            if (property == null) continue;

            var value = property.GetValue(message);

            // Check if property was added after target version
            if (propertyInfo.AddedInVersion.HasValue && propertyInfo.AddedInVersion > targetVersion)
            {
                if (value != null && !IsDefaultValue(value, property.PropertyType))
                {
                    errors.Add($"Property '{propertyInfo.Name}' was added in version {propertyInfo.AddedInVersion} " +
                              $"but target version is {targetVersion}");
                }
            }

            // Check deprecated properties
            if (propertyInfo.DeprecatedInVersion.HasValue && targetVersion >= propertyInfo.DeprecatedInVersion)
            {
                if (value != null && !IsDefaultValue(value, property.PropertyType))
                {
                    var warning = $"Property '{propertyInfo.Name}' is deprecated since version {propertyInfo.DeprecatedInVersion}";
                    if (!string.IsNullOrEmpty(propertyInfo.DeprecationReason))
                        warning += $": {propertyInfo.DeprecationReason}";
                    if (!string.IsNullOrEmpty(propertyInfo.ReplacedBy))
                        warning += $" (replaced by {propertyInfo.ReplacedBy})";

                    warnings.Add(warning);
                }
            }
        }

        return new MessageVersionValidationResult(
            errors.Count == 0,
            errors.AsReadOnly(),
            warnings.AsReadOnly()
        );
    }

    /// <summary>
    /// Gets all versions that have been registered for a message type
    /// </summary>
#if NET6_0_OR_GREATER
    public IEnumerable<MessageVersion> GetKnownVersions([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type messageType)
#else
    public IEnumerable<MessageVersion> GetKnownVersions(Type messageType)
#endif
    {
        // In a more advanced implementation, this could return all known versions
        // from a registry or database. For now, return the current version.
        yield return GetVersion(messageType);
    }

#if NET6_0_OR_GREATER
    private IEnumerable<MessagePropertyInfo> AnalyzeProperties([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type messageType)
#else
    private IEnumerable<MessagePropertyInfo> AnalyzeProperties(Type messageType)
#endif
    {
        var properties = messageType.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        foreach (var property in properties)
        {
            var addedInVersion = property.GetCustomAttribute<AddedInVersionAttribute>()?.Version;
            var deprecatedAttribute = property.GetCustomAttribute<DeprecatedInVersionAttribute>();

            yield return new MessagePropertyInfo(
                property.Name,
                property.PropertyType,
                addedInVersion,
                deprecatedAttribute?.Version,
                deprecatedAttribute?.Reason,
                deprecatedAttribute?.ReplacedBy
            );
        }
    }

    private static string GetMessageTypeName(Type messageType)
    {
        // Use full name for uniqueness, but could be customized
        return messageType.FullName ?? messageType.Name;
    }

#if NET6_0_OR_GREATER
    private static bool IsDefaultValue(object value, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type type)
#else
    private static bool IsDefaultValue(object value, Type type)
#endif
    {
        if (value == null) return !type.IsValueType || Nullable.GetUnderlyingType(type) != null;

        if (type.IsValueType)
        {
            var defaultValue = Activator.CreateInstance(type);
            return value.Equals(defaultValue);
        }

        return false;
    }
}

/// <summary>
/// Interface for resolving message versions
/// </summary>
public interface IMessageVersionResolver
{
    /// <summary>
    /// Gets the version of a message type
    /// </summary>
#if NET6_0_OR_GREATER
    MessageVersion GetVersion([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type messageType);
#else
    MessageVersion GetVersion(Type messageType);
#endif

    /// <summary>
    /// Gets the version of a message instance
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Resolving message version from a runtime instance type uses reflection. Pass a statically typed message or implement IVersionedMessage.")]
#endif
    MessageVersion GetVersion(IMessage message);

    /// <summary>
    /// Gets comprehensive version information for a message type
    /// </summary>
#if NET6_0_OR_GREATER
    MessageVersionInfo GetVersionInfo([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicProperties)] Type messageType);
#else
    MessageVersionInfo GetVersionInfo(Type messageType);
#endif

    /// <summary>
    /// Validates that a message conforms to version constraints
    /// </summary>
#if NET8_0_OR_GREATER
    [RequiresUnreferencedCode("Validating message properties against version constraints uses reflection and is not compatible with NativeAOT.")]
#endif
    MessageVersionValidationResult ValidateMessage(IMessage message, MessageVersion targetVersion);

    /// <summary>
    /// Gets all known versions for a message type
    /// </summary>
#if NET6_0_OR_GREATER
    IEnumerable<MessageVersion> GetKnownVersions([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type messageType);
#else
    IEnumerable<MessageVersion> GetKnownVersions(Type messageType);
#endif
}

/// <summary>
/// Comprehensive information about a message type's versioning
/// </summary>
public class MessageVersionInfo(
    Type messageType,
    MessageVersion version,
    string typeName,
    IReadOnlyList<MessagePropertyInfo> properties)
{
    /// <summary>
    /// Gets message type.
    /// </summary>
    public Type MessageType { get; } = messageType;
    /// <summary>
    /// Gets version.
    /// </summary>
    public MessageVersion Version { get; } = version;
    /// <summary>
    /// Gets type name.
    /// </summary>
    public string TypeName { get; } = typeName;
    /// <summary>
    /// Gets properties.
    /// </summary>
    public IReadOnlyList<MessagePropertyInfo> Properties { get; } = properties;
}

/// <summary>
/// Information about a property in a versioned message
/// </summary>
public class MessagePropertyInfo(
    string name,
    Type propertyType,
    MessageVersion? addedInVersion = null,
    MessageVersion? deprecatedInVersion = null,
    string? deprecationReason = null,
    string? replacedBy = null)
{
    /// <summary>
    /// Gets name.
    /// </summary>
    public string Name { get; } = name;
    /// <summary>
    /// Gets property type.
    /// </summary>
    public Type PropertyType { get; } = propertyType;
    /// <summary>
    /// Gets added in version.
    /// </summary>
    public MessageVersion? AddedInVersion { get; } = addedInVersion;
    /// <summary>
    /// Gets deprecated in version.
    /// </summary>
    public MessageVersion? DeprecatedInVersion { get; } = deprecatedInVersion;
    /// <summary>
    /// Gets deprecation reason.
    /// </summary>
    public string? DeprecationReason { get; } = deprecationReason;
    /// <summary>
    /// Gets replaced by.
    /// </summary>
    public string? ReplacedBy { get; } = replacedBy;
    /// <summary>
    /// Executes is deprecated.
    /// </summary>

    public bool IsDeprecated(MessageVersion version) =>
        DeprecatedInVersion.HasValue && version >= DeprecatedInVersion.Value;
    /// <summary>
    /// Executes is available.
    /// </summary>

    public bool IsAvailable(MessageVersion version) =>
        !AddedInVersion.HasValue || version >= AddedInVersion.Value;
}

/// <summary>
/// Result of message version validation
/// </summary>
public class MessageVersionValidationResult(bool isValid, IReadOnlyList<string> errors, IReadOnlyList<string> warnings)
{
    /// <summary>
    /// Gets is valid.
    /// </summary>
    public bool IsValid { get; } = isValid;
    /// <summary>
    /// Gets errors.
    /// </summary>
    public IReadOnlyList<string> Errors { get; } = errors;
    /// <summary>
    /// Gets warnings.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; } = warnings;
    /// <summary>
    /// Gets has warnings.
    /// </summary>

    public bool HasWarnings => Warnings.Count > 0;
    /// <summary>
    /// Gets has errors.
    /// </summary>
    public bool HasErrors => Errors.Count > 0;
}
