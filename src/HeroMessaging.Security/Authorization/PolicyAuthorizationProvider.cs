using System.Collections.Concurrent;
using System;
using System.Security.Claims;
using HeroMessaging.Abstractions.Security;

namespace HeroMessaging.Security.Authorization;

/// <summary>
/// Provides policy-based authorization for message operations
/// </summary>
public sealed class PolicyAuthorizationProvider : IAuthorizationProvider
{
    private static readonly Task<AuthorizationResult> SuccessResultTask = Task.FromResult(AuthorizationResult.Success());
    private static readonly Task<bool> TrueTask = Task.FromResult(true);
    private static readonly Task<bool> FalseTask = Task.FromResult(false);

    private readonly ConcurrentDictionary<PolicyKey, AuthorizationPolicy> _typedPolicies = new();
    private ConcurrentDictionary<string, AuthorizationPolicy>? _customPolicies;
    private readonly bool _requireAuthenticatedUser;

    /// <summary>
    /// Creates a new policy-based authorization provider
    /// </summary>
    /// <param name="requireAuthenticatedUser">Whether to require authenticated users for all operations</param>
    public PolicyAuthorizationProvider(bool requireAuthenticatedUser = true)
    {
        _requireAuthenticatedUser = requireAuthenticatedUser;
    }

    /// <summary>
    /// Registers an authorization policy
    /// </summary>
    public void AddPolicy(string name, AuthorizationPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Policy name cannot be empty", nameof(name));
        if (policy is null)
            throw new ArgumentNullException(nameof(policy));

        var separatorIndex = name.IndexOf(':');
        if (separatorIndex >= 0 && name.IndexOf(':', separatorIndex + 1) < 0)
        {
            _typedPolicies[new PolicyKey(name[..separatorIndex], name[(separatorIndex + 1)..])] = policy;
            return;
        }

        var custom = Volatile.Read(ref _customPolicies);
        if (custom is null)
        {
            var created = new ConcurrentDictionary<string, AuthorizationPolicy>(StringComparer.OrdinalIgnoreCase);
            custom = Interlocked.CompareExchange(ref _customPolicies, created, null) ?? created;
        }

        custom[name] = policy;
    }

    /// <summary>
    /// Registers a role-based policy
    /// </summary>
    public void RequireRole(string messageType, string operation, params ReadOnlySpan<string> roles)
    {
        var policyName = GetPolicyName(messageType, operation);
        var policy = new AuthorizationPolicy(policyName)
            .RequireAuthenticatedUser()
            .RequireRole(roles);

        _typedPolicies[new PolicyKey(messageType, operation)] = policy;
    }

    /// <summary>
    /// Registers a claim-based policy
    /// </summary>
    public void RequireClaim(string messageType, string operation, string claimType, params ReadOnlySpan<string> allowedValues)
    {
        var policyName = GetPolicyName(messageType, operation);
        var policy = new AuthorizationPolicy(policyName)
            .RequireAuthenticatedUser()
            .RequireClaim(claimType, allowedValues);

        _typedPolicies[new PolicyKey(messageType, operation)] = policy;
    }

    /// <summary>
    /// Allows anonymous access for a specific message type and operation
    /// </summary>
    public void AllowAnonymous(string messageType, string operation)
    {
        var policyName = GetPolicyName(messageType, operation);
        var policy = new AuthorizationPolicy(policyName)
            .AllowAnonymous();

        _typedPolicies[new PolicyKey(messageType, operation)] = policy;
    }
    /// <summary>
    /// Executes authorize async.
    /// </summary>

    public Task<AuthorizationResult> AuthorizeAsync(
        ClaimsPrincipal? principal,
        string messageType,
        string operation,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(messageType))
            throw new ArgumentException("Message type cannot be empty", nameof(messageType));

        if (string.IsNullOrWhiteSpace(operation))
            throw new ArgumentException("Operation cannot be empty", nameof(operation));

        // Check for specific policy without allocating a concatenated key string.
        if (_typedPolicies.TryGetValue(new PolicyKey(messageType, operation), out var policy))
        {
            var result = policy.Evaluate(principal);
            return result.Succeeded ? SuccessResultTask : Task.FromResult(result);
        }

        // Check for wildcard message type policy.
        if (_typedPolicies.TryGetValue(new PolicyKey("*", operation), out var wildcardPolicy))
        {
            var result = wildcardPolicy.Evaluate(principal);
            return result.Succeeded ? SuccessResultTask : Task.FromResult(result);
        }

        if (_customPolicies is { } custom)
        {
            if (custom.TryGetValue(GetPolicyName(messageType, operation), out var customPolicy))
            {
                var result = customPolicy.Evaluate(principal);
                return result.Succeeded ? SuccessResultTask : Task.FromResult(result);
            }

            if (custom.TryGetValue(GetPolicyName("*", operation), out var customWildcardPolicy))
            {
                var result = customWildcardPolicy.Evaluate(principal);
                return result.Succeeded ? SuccessResultTask : Task.FromResult(result);
            }
        }

        // Default behavior: require authenticated user if configured
        if (_requireAuthenticatedUser)
        {
            if (principal?.Identity?.IsAuthenticated != true)
            {
                return Task.FromResult(AuthorizationResult.Failure(
                    "Authentication required for message operation",
                    "Unauthenticated"));
            }
        }

        return SuccessResultTask;
    }
    /// <summary>
    /// Executes has permission async.
    /// </summary>

    public Task<bool> HasPermissionAsync(
        ClaimsPrincipal? principal,
        string permission,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(permission))
            throw new ArgumentException("Permission cannot be empty", nameof(permission));

        if (principal is null)
            return FalseTask;

        foreach (var claim in principal.Claims)
        {
            if (claim.Type == "permission"
                && claim.Value.Equals(permission, StringComparison.OrdinalIgnoreCase))
            {
                return TrueTask;
            }
        }

        return FalseTask;
    }

    private static string GetPolicyName(string messageType, string operation)
    {
        return $"{messageType}:{operation}";
    }

    private readonly struct PolicyKey(string messageType, string operation) : IEquatable<PolicyKey>
    {
        private readonly string _messageType = messageType;
        private readonly string _operation = operation;

        public bool Equals(PolicyKey other)
            => StringComparer.OrdinalIgnoreCase.Equals(_messageType, other._messageType)
               && StringComparer.OrdinalIgnoreCase.Equals(_operation, other._operation);

        public override bool Equals(object? obj) => obj is PolicyKey other && Equals(other);

        public override int GetHashCode()
        {
            var h1 = StringComparer.OrdinalIgnoreCase.GetHashCode(_messageType);
            var h2 = StringComparer.OrdinalIgnoreCase.GetHashCode(_operation);
#if NETSTANDARD2_0
            unchecked
            {
                return (h1 * 397) ^ h2;
            }
#else
            return HashCode.Combine(h1, h2);
#endif
        }
    }
}

/// <summary>
/// Represents an authorization policy with requirements
/// </summary>
public sealed class AuthorizationPolicy
{
    private bool _requireAuthentication = true;
    private bool _allowAnonymous;
    private readonly HashSet<string> _requiredRoles;
    /// <summary>
    /// Represents required claims.
    /// </summary>
    private readonly Dictionary<string, HashSet<string>> _requiredClaims;
    private readonly List<Func<ClaimsPrincipal, bool>> _customRequirements;
    /// <summary>
    /// Gets name.
    /// </summary>

    public string Name { get; }
    /// <summary>
    /// Initializes a new instance of the <see cref="AuthorizationPolicy"/> class.
    /// </summary>

    public AuthorizationPolicy(string name)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _requiredRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _requiredClaims = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        _customRequirements = [];
    }

    /// <summary>
    /// Requires an authenticated user
    /// </summary>
    public AuthorizationPolicy RequireAuthenticatedUser()
    {
        _requireAuthentication = true;
        _allowAnonymous = false;
        return this;
    }

    /// <summary>
    /// Allows anonymous access
    /// </summary>
    public AuthorizationPolicy AllowAnonymous()
    {
        _allowAnonymous = true;
        _requireAuthentication = false;
        return this;
    }

    /// <summary>
    /// Requires the user to be in one of the specified roles
    /// </summary>
    public AuthorizationPolicy RequireRole(params ReadOnlySpan<string> roles)
    {
        if (roles.Length == 0)
            throw new ArgumentException("At least one role is required", nameof(roles));

        var addedAny = false;
        foreach (var role in roles)
        {
            if (!string.IsNullOrWhiteSpace(role))
            {
                _requiredRoles.Add(role);
                addedAny = true;
            }
        }

        if (!addedAny)
            throw new ArgumentException("At least one non-whitespace role is required", nameof(roles));

        return this;
    }

    /// <summary>
    /// Requires the user to have a specific claim
    /// </summary>
    public AuthorizationPolicy RequireClaim(string claimType, params ReadOnlySpan<string> allowedValues)
    {
        if (string.IsNullOrWhiteSpace(claimType))
            throw new ArgumentException("Claim type cannot be empty", nameof(claimType));

        if (allowedValues.Length > 0)
        {
            var hasValidValue = false;
            foreach (var value in allowedValues)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    hasValidValue = true;
                    break;
                }
            }

            if (!hasValidValue)
                throw new ArgumentException("At least one non-whitespace claim value is required when allowed values are specified", nameof(allowedValues));
        }

        if (!_requiredClaims.TryGetValue(claimType, out var values))
        {
            values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _requiredClaims[claimType] = values;
        }

        foreach (var value in allowedValues)
        {
            if (!string.IsNullOrWhiteSpace(value))
                values.Add(value);
        }

        return this;
    }

    /// <summary>
    /// Adds a custom authorization requirement
    /// </summary>
    public AuthorizationPolicy RequireAssertion(Func<ClaimsPrincipal, bool> requirement)
    {
        if (requirement == null)
            throw new ArgumentNullException(nameof(requirement));

        _customRequirements.Add(requirement);
        return this;
    }

    /// <summary>
    /// Evaluates the policy against a principal
    /// </summary>
    public AuthorizationResult Evaluate(ClaimsPrincipal? principal)
    {
        // Allow anonymous if configured
        if (_allowAnonymous)
            return AuthorizationResult.Success();

        if (principal is null)
        {
            return AuthorizationResult.Failure(
                $"Policy '{Name}' requires an authenticated user",
                "Unauthenticated");
        }

        // Check authentication requirement (any identity being authenticated is sufficient)
        if (_requireAuthentication)
        {
            var isAnyAuthenticated = false;
            foreach (var identity in principal.Identities)
            {
                if (identity.IsAuthenticated)
                {
                    isAnyAuthenticated = true;
                    break;
                }
            }

            if (!isAnyAuthenticated)
            {
                return AuthorizationResult.Failure(
                    $"Policy '{Name}' requires an authenticated user",
                    "Unauthenticated");
            }
        }

        // Check role requirements (case-insensitive via _requiredRoles comparer, O(claims), zero alloc)
        if (_requiredRoles.Count > 0)
        {
            var hasRequiredRole = false;
            foreach (var claim in principal.Claims)
            {
                if (claim.Type == ClaimTypes.Role && _requiredRoles.Contains(claim.Value))
                {
                    hasRequiredRole = true;
                    break;
                }
            }

            if (!hasRequiredRole)
            {
                return AuthorizationResult.InsufficientPermissions(
                    $"Required roles: {string.Join(", ", _requiredRoles)}");
            }
        }

        // Check claim requirements
        foreach (var claimRequirement in _requiredClaims)
        {
            var claimType = claimRequirement.Key;
            var allowedValues = claimRequirement.Value;

            if (allowedValues.Count == 0)
            {
                // Just require the claim exists
                var hasClaim = false;
                foreach (var claim in principal.Claims)
                {
                    if (claim.Type == claimType)
                    {
                        hasClaim = true;
                        break;
                    }
                }

                if (!hasClaim)
                {
                    return AuthorizationResult.InsufficientPermissions($"Required claim: {claimType}");
                }
            }
            else
            {
                // Require specific claim values
                var hasValidClaim = false;
                foreach (var claim in principal.Claims)
                {
                    if (claim.Type == claimType && allowedValues.Contains(claim.Value))
                    {
                        hasValidClaim = true;
                        break;
                    }
                }

                if (!hasValidClaim)
                {
                    return AuthorizationResult.InsufficientPermissions(
                        $"Required claim: {claimType} with values: {string.Join(", ", allowedValues)}");
                }
            }
        }

        // Check custom requirements
        foreach (var requirement in _customRequirements)
        {
            try
            {
                if (!requirement(principal))
                {
                    return AuthorizationResult.Failure(
                        $"Custom authorization requirement failed for policy '{Name}'",
                        "CustomRequirementFailed");
                }
            }
            catch (Exception ex)
            {
                return AuthorizationResult.Failure(
                    $"Custom authorization requirement threw exception: {ex.Message}",
                    "CustomRequirementException");
            }
        }

        return AuthorizationResult.Success();
    }
}
