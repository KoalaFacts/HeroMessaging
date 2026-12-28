# HeroMessaging Development Guidelines for Claude Code

Development guidelines for Claude Code and AI assistants. Last updated: 2026-12-28

## Constitutional Principles
1. **Code Quality & Maintainability**: SOLID principles, clear naming, low complexity
2. **Testing Excellence**: TDD, 80%+ coverage, Xunit.v3 exclusively
3. **User Experience Consistency**: Intuitive APIs, actionable errors, semantic versioning
4. **Performance & Efficiency**: <1ms overhead, zero-allocation paths, 100K+ msg/s
5. **Architectural Governance**: ADRs for decisions, plugin architecture, multi-framework support
6. **Task Verification Protocol**: Every task must be verified before marking as finished

Before claiming a change works, use the `.claude/skills/verification-first` and `.claude/skills/verify-heromessaging` skills (done criteria, real-boundary evidence, independent verdict).
The scheduled development task follows `.claude/skills/advance-heromessaging` (goal, gate, work order, authority).

## Active Technologies
- **Language**: C# 14 (`LangVersion` 14.0 in Directory.Build.props); library packages under `src/` multi-target `netstandard2.0;netstandard2.1;net8.0;net9.0;net10.0;net11.0` (the source generator targets `netstandard2.0` with `LangVersion` latest); test projects run on `net8.0–net11.0` (with runtime `netstandard2.0` assembly verification in `tests/HeroMessaging.NetStandardCompat.Tests`); benchmark projects stay on `net8.0–net10.0` until BenchmarkDotNet supports .NET 11
- **Testing**: Xunit.v3, Microsoft.Testing.Platform (configured via `global.json`), BenchmarkDotNet, Coverlet, ReportGenerator
- **Build**: MSBuild, `Directory.Build.props` for shared configuration, `Directory.Packages.props` for Central Package Management (`ManagePackageVersionsCentrally` + `CentralPackageTransitivePinningEnabled`)
- **CI/CD**: GitHub Actions with cross-platform matrix testing
- **Dependencies**: Microsoft.Extensions.* (core), PolySharp (polyfills)

## Project Structure
```
src/
├── HeroMessaging/                          # Core library
├── HeroMessaging.Abstractions/             # Interfaces and contracts
├── HeroMessaging.RingBuffer/               # Ring buffer primitives
├── HeroMessaging.SourceGenerators/         # Roslyn source generators
├── HeroMessaging.Security/                 # Security plugin
├── HeroMessaging.Transport.RabbitMQ/       # RabbitMQ transport
├── HeroMessaging.Storage.{Provider}/       # Storage plugins (PostgreSql, SqlServer)
├── HeroMessaging.Serialization.{Format}/   # Serialization plugins (Json, MessagePack, Protobuf)
└── HeroMessaging.Observability.{Tool}/     # Observability plugins (OpenTelemetry, HealthChecks)

tests/
├── HeroMessaging.Tests/                    # Core unit and integration tests
├── HeroMessaging.{Package}.Tests/          # Per-package tests
├── HeroMessaging.Architecture.Tests/       # Architecture rules
├── HeroMessaging.Tests.Shared/             # Shared test helpers
├── HeroMessaging.Benchmarks/               # Performance benchmarks
└── NativeAotConsumer/                      # Packaged NativeAOT consumer check

benchmarks/HeroMessaging.CompetitiveBenchmarks/  # MassTransit comparison

.github/workflows/                          # CI/CD automation
```

## Commands
```bash
# Build and test (fast feedback)
dotnet build
dotnet test --filter-trait "Category=Unit"         # <30s target
dotnet test --filter-trait "Category=Integration"  # <2min target
dotnet test                                 # <5min full suite

# Coverage analysis
dotnet test --project tests/HeroMessaging.Tests --filter-not-trait Category=Integration --coverlet --coverlet-output-format cobertura
reportgenerator -reports:**/coverage.cobertura*.xml -targetdir:coverage-report

# Performance benchmarks
dotnet run --project tests/HeroMessaging.Benchmarks --configuration Release

# Multi-framework testing
dotnet test --framework net8.0
dotnet test --framework net9.0
dotnet test --framework net10.0
dotnet test --framework net11.0
```

## Code Style & Quality Standards

### Constitutional Requirements
- **Testing Framework**: Xunit.v3 exclusively (no FluentAssertions)
- **TDD Approach**: Tests written before implementation
- **Coverage Target**: 80% minimum (100% for public APIs)
- **Performance**: <1ms p99 latency, >100K msg/s throughput
- **Quality Gates**: Coverage thresholds, performance regression detection (10% tolerance)
- **Warning Policy**: Fix linting/build warnings in code; do not silence them with `NoWarn`, pragma suppression, or rule disabling as the primary response. Exception: test and benchmark projects do not require XML documentation output because they are not shipped as public APIs.

### Naming Conventions
- **Extension Classes**: `ExtensionsTo{TargetType}` in target namespace
- **Test Classes**: `{ClassUnderTest}Tests` with descriptive test method names
- **Benchmark Classes**: `{Feature}Benchmarks` with `[Benchmark]` methods
- **Categories**: Use `[Trait("Category", "Unit|Integration|Architecture|Contract|Performance")]`
- **Private Instance Fields**: `_camelCase` (e.g., `_logger`, `_messageStore`)
- **Static Readonly Fields**: `PascalCase` (e.g., `DefaultOptions`, `EmptyResult`)
- **Constants**: `PascalCase` (e.g., `DefaultMaxDecompressedSize`, `Send`)

### Code Organization
- **Primary Constructors**: Use primary-constructor syntax for services and decorators
- **Lock fields**: Use `System.Threading.Lock` under `#if NET9_0_OR_GREATER` and `object` otherwise; prefer `params ReadOnlySpan<T>` for new `params` APIs
- **Plugin Architecture**: Separate packages for different concerns
- **Decorator Pattern**: For cross-cutting concerns (logging, retry, metrics)
- **Builder Pattern**: Fluent configuration APIs
- **Error Handling**: Actionable error messages with remediation steps

### Collection Initialization Rules
- **ImmutableDictionary**: Use `ImmutableDictionary<K, V>.Empty` instead of collection expressions `[]`
  - Collection expressions don't work for `ImmutableDictionary` in readonly record structs
  - Example: `Metadata = ImmutableDictionary<string, object>.Empty;` (correct)
  - Example: `Metadata = [];` (incorrect - causes CS1729 error)
  - IDE0301 is disabled in editorconfig because it falsely suggests `[]` for ImmutableDictionary
- **ImmutableArray**: Use `[]` or `ImmutableArray<T>.Empty` (both work)
- **Regular arrays/lists**: Use `[]` collection expressions (C# 12 feature)

### Test Patterns
```csharp
// Unit test structure
[Fact]
[Trait("Category", "Unit")]
public void MethodName_Scenario_ExpectedOutcome()
{
    // Arrange
    var dependency = new Mock<IDependency>();
    var sut = new SystemUnderTest(dependency.Object);

    // Act
    var result = sut.MethodName(input);

    // Assert
    Assert.True(result.Success);
    dependency.Verify(x => x.Method(), Times.Once);
}

// Performance benchmark structure
[Benchmark]
[BenchmarkCategory("MessageProcessing")]
public async Task ProcessMessage_Latency()
{
    await _processor.ProcessAsync(_testMessage);
}

// Integration test structure
[Fact]
[Trait("Category", "Integration")]
public async Task EndToEnd_WithRealDependencies_WorksCorrectly()
{
    // Use real services, test component interactions
    // Ensure proper cleanup in Dispose or using statements
}
```

### Performance Standards
- **Latency Targets**: <1ms p99 for message processing overhead
- **Throughput Targets**: >100K messages/second single-threaded capability
- **Memory Targets**: <1KB allocation per message in steady state
- **Regression Detection**: Fail CI if performance drops >10% from baseline
- **Benchmarking**: Use BenchmarkDotNet for all performance claims

### Documentation Requirements
- **XML Documentation**: All public APIs must have comprehensive XML docs
- **Error Messages**: Include error code, message, and resolution steps
- **Test Documentation**: Test names should be self-documenting
- **Architecture Decisions**: Document significant decisions in ADR format

## Development Workflow

### Test-Driven Development
1. **Write Test First**: Constitutional requirement, test must fail initially
2. **Implement Minimum**: Write minimal code to make test pass
3. **Refactor**: Improve code quality while keeping tests green
4. **Coverage Check**: Ensure 80% coverage minimum, 100% for public APIs
5. **Task Verification**: Verify deliverable meets requirements before marking task complete

### Quality Assurance
- **Code Review**: All code requires peer review with constitutional compliance check
- **Automated Gates**: Coverage, performance, and quality thresholds enforced in CI
- **Cross-Platform**: Test on Windows, Linux, macOS with all supported .NET versions
- **Plugin Isolation**: Each plugin must be independently testable

### Performance Monitoring
- **Continuous Benchmarking**: Performance tests run on every PR
- **Baseline Management**: Track performance trends, update baselines carefully
- **Regression Alerts**: Automated alerts for performance degradation >10%
- **Comparison Standards**: Benchmark against gRPC/HTTP2 performance levels

## Idempotency Framework Guidelines

### Overview
The idempotency framework provides exactly-once semantics for at-least-once delivery scenarios through response caching. It's implemented as a decorator in the processing pipeline.

### Implementation Status
- **Phase 1 (Complete)**: Core abstractions, in-memory storage, unit tests
- **Phase 2 (Pipeline Integration Complete — R13 Done)**: Configuration API (`WithIdempotency`) and SQL Server/PostgreSQL storage exist with integration tests; `EventBus` applies the decorator through `MessageProcessingPipelineBuilder.UseIdempotency()` with handler-scoped keys and runs each handler in its own transaction with commit-deferred success records when `WithTransactions()` is configured (R13 step 3b-2a); `CommandProcessor` deduplicates commands with and without a response the same way (a redelivered command with a response returns the cached response); `QueryProcessor` deduplicates queries by message with keys naming the query type; `InboxProcessor` uses the registered `IIdempotencyPolicy` for retry classification and clears inherited ambient commit scopes; and `IdempotentMessageTransportDecorator` wraps registered `IMessageTransport` instances for direct consumer deduplication (bypassed by `InboxTransportSubscription` so Inbox metrics still count duplicates) (R13 step 3b-2b)
- **Phase 3 (Planned)**: Advanced key generators, concurrency handling, benchmarks
- **Phase 4 (Planned)**: Documentation, samples, performance optimization

### Core Components
```
HeroMessaging.Abstractions.Idempotency/
├── IIdempotencyStore          # Storage abstraction (Get, Store, Cleanup)
├── IIdempotencyKeyGenerator   # Key generation strategy
├── IIdempotencyPolicy         # TTL and failure classification policy
├── IdempotencyResponse        # Cached response model
└── IdempotencyStatus          # Success/Failure enumeration

HeroMessaging.Idempotency/
├── DefaultIdempotencyPolicy    # Production-ready exception classification
├── MessageIdKeyGenerator       # Default: idempotency:{MessageId}
├── InMemoryIdempotencyStore    # Thread-safe in-memory storage with TTL
└── Decorators/IdempotencyDecorator  # Pipeline decorator
```

### Design Principles
1. **Response Caching**: Cache both success results and idempotent failures
2. **Exception Classification**: Distinguish idempotent (cache) vs transient (retry) failures
3. **TTL Management**: Separate TTLs for successes (24h default) and failures (1h default)
4. **Storage Agnostic**: Pluggable storage backends (in-memory, SQL Server, PostgreSQL)
5. **Pipeline Integration**: Position after validation, before retry/circuit breaker

### Exception Classification Strategy
The `DefaultIdempotencyPolicy.IsIdempotentFailure()` classifies exceptions:

**Idempotent (cache these)**:
- `ArgumentException` and derivatives - Invalid input
- `InvalidOperationException` - Business rule violations
- `NotSupportedException` - Unsupported operations
- `FormatException` - Invalid formats
- `UnauthorizedAccessException` - Authorization failures
- `KeyNotFoundException` - Missing data

**Non-Idempotent (retry these)**:
- `TimeoutException` - Transient timeouts
- `TaskCanceledException`, `OperationCanceledException` - Cancellations
- `IOException` - I/O errors
- `HttpRequestException`, `SocketException` - Network errors
- **Unknown exceptions** - Conservative default (don't cache)

### Key Generation Patterns
**MessageId (Default)**:
- Format: `idempotency:{MessageId}`
- Use case: Standard message deduplication
- Pros: Simple, globally unique, fast (no hashing)
- Cons: Doesn't detect semantically identical messages with different IDs

**Content Hash (Phase 3)**:
- Format: `idempotency:hash:{SHA256(message)}`
- Use case: Detect duplicate content with different MessageIds
- Pros: Semantic deduplication
- Cons: Hash computation overhead (~0.1ms)

### Testing Guidelines
- **Unit Tests**: 100% coverage for all public APIs
- **FakeTimeProvider**: Use `Microsoft.Extensions.Time.Testing.FakeTimeProvider` for deterministic TTL testing
- **Concurrency Tests**: Verify thread-safety of storage operations
- **Integration Tests**: End-to-end pipeline tests with real handlers

### Code Examples
```csharp
// Creating a policy with custom TTLs
var policy = new DefaultIdempotencyPolicy(
    successTtl: TimeSpan.FromDays(7),      // Financial transactions
    failureTtl: TimeSpan.FromHours(1),     // Allow retry after fixes
    cacheFailures: true                     // Cache idempotent failures
);

// Using in-memory store (testing/non-persistent scenarios)
var store = new InMemoryIdempotencyStore(TimeProvider.System);

// Decorator usage (manual construction for testing)
var decorator = new IdempotencyDecorator(
    inner: actualHandler,
    store: store,
    policy: policy,
    logger: logger,
    timeProvider: TimeProvider.System
);

var result = await decorator.ProcessAsync(message, context, cancellationToken);
```

### Configuration API
```csharp
services.AddHeroMessaging(builder =>
{
    builder.WithIdempotency(idempotency =>
    {
        idempotency
            .UseInMemoryStore()
            .WithSuccessTtl(TimeSpan.FromDays(7))
            .WithFailureTtl(TimeSpan.FromHours(1))
            .WithFailureCaching(true);
    });
});
```
For durable storage, call `services.AddSqlServerIdempotencyStore(...)` or `services.AddPostgreSqlIdempotencyStore(...)` before `WithIdempotency`; the builder registers its defaults with `TryAdd`. The builder also registers a `Func<IMessageProcessor, IdempotencyDecorator>` factory for manual pipelines. `EventBus` inserts the decorator automatically (after validation, before error handling/retry) with keys `{configured key}:handler:{handler type}`, and under `WithTransactions()` runs each handler in its own transaction while deferring success records until commit (clearing any inherited `IdempotencyCommitScope` at the `ActionBlock` boundary and marking transaction-layer failures non-cacheable); `CommandProcessor` does the same for commands with and without a response, and under `WithTransactions()`/`WithCommandTransactions()` writes the success record only after the transaction commits; `QueryProcessor` deduplicates queries with keys `{configured key}:handler:{query type}`; `InboxProcessor` classifies retries with the registered `IIdempotencyPolicy` and clears inherited ambient scopes; and registered `IMessageTransport` instances are wrapped by `IdempotentMessageTransportDecorator` (preserving `IConfirmedQueueTransport`/`IConfirmedPublishTransport`) so direct transport consumers share consumer-scoped deduplication (register external transport plugins such as `WithRabbitMq(...)` before `WithIdempotency()`).

### Architecture Documentation
See [ADR 0005: Idempotency Framework](docs/adr/0005-idempotency-framework.md) for comprehensive architecture decisions, trade-offs, and implementation plan.

## Recent Changes
1. **Stabilization (PR #199)**: Deduplicated `PooledByteBufferWriter` into `src/Shared/PooledByteBufferWriter.cs` (linked into `HeroMessaging`, `Serialization.Json`, `Serialization.MessagePack`), added `tests/HeroMessaging.NetStandardCompat.Tests` verifying `netstandard2.0` `CompatibilityHelpers` and BouncyCastle `CryptoCompat` at runtime, and synced docs/ledgers (2026-12-28)
2. **C6 CI decoupling (PR #198, `b1375c3`)**: Moved `macos-latest` into a dedicated `unit-tests-macos` job on nightly `schedule` and `workflow_dispatch` so macOS runner provisioning cancellations no longer fail `Quality Gates & Validation` or skip `In-Process Performance Comparison` on PRs (2026-12-28)
3. **Storage AOT type resolution (PR #197, `df1deb6`)**: Added zero-alloc `IMessageTypeResolver`/`RegisteredMessageTypeResolver`, `DefaultMessageTypeResolver`, and enabled `IsAotCompatible=true` on `PostgreSql` and `SqlServer` storage (9/12 libraries) (2026-12-28)
4. **netstandard2.0/2.1, AOT annotations & zero-alloc hot paths (PR #196, `61cb0be`)**: Added `netstandard2.0;netstandard2.1` TFMs across all shipped libraries, `IsAotCompatible=true` on 7/12 libraries with DI `DynamicallyAccessedMembers`, `QueryHandlerInvokerCache`, zero-alloc sync fast paths in `CommandProcessor`/`QueryProcessor`, and fixed-size `long[]` ring buffer in `ProcessorMetricsCollector` (2026-12-28)
5. **Two-tier CPM dependency upgrade (PR #195, `53d2502`)**: Split `Directory.Packages.props` between `net10.0`/`net11.0` and `net8.0`/`net9.0`/`netstandard2.x`, plus `Npgsql` and `System.Collections.Immutable` TFM splits (2026-12-27)
6. **R13 step 3b-2b (PR #181, `7dcbdc4`)**: Completed R13 pipeline integration across `InboxProcessor` (`IIdempotencyPolicy` retry classification + ambient scope clearing) and direct transport consumers (`IdempotentMessageTransportDecorator`, capability-preserving `IConfirmedQueueTransport`/`IConfirmedPublishTransport` decoration, consumer-scoped keys, `InboxTransportSubscription` bypass) (2026-12-27)
7. **C5 CI matrix optimization (PR #182, `5274fa0`)**: Reduced macOS PR/push runner demand before full decoupling in C6 (2026-12-27)
8. **Phase 3 RSI (PR #180, `8d307cf`)**: Added `HeroMessaging.RingBuffer` to `HeroMessaging.slnx`, locked `IdempotencyCommitScope` to eliminate the `TryDefer` vs `End`/`CompleteAsync` duplicate-write race, added `CentralPackageManagementTests` architecture guards, and synced docs/skills (2026-12-26)
9. **R13 step 3b-2a (PR #179, `5370e62`)**: Per-handler `EventBus` transactions under `WithTransactions()`, commit-deferred idempotency success records, cross-`ActionBlock` scope isolation, and non-cacheable transaction-layer failure classification (2026-12-26)
10. **C4 Central Package Management (PR #177, `37d1e7a`)**: `Directory.Packages.props` with `CentralPackageTransitivePinningEnabled=true` pinning `System.Text.Json`, `Microsoft.Bcl.Cryptography`, and `System.Security.Cryptography.Pkcs` to `10.0.16`, clearing all 125 `NU1903` warnings; enforced by `CentralPackageManagementTests` (2026-12-26)

## Plugin Development Guidelines
- **Isolation**: Each plugin package must be independently buildable and testable
- **Dependencies**: External dependencies isolated to plugin packages only
- **Configuration**: Use builder pattern for plugin configuration
- **Testing**: Plugin-specific test projects with integration test coverage
- **Documentation**: Each plugin needs quickstart guide and API documentation

## Error Handling Patterns
```csharp
// Constitutional requirement: actionable error messages
public class ProcessingException : Exception
{
    public string ErrorCode { get; }
    public string[] RemediationSteps { get; }

    public ProcessingException(string errorCode, string message, string[] remediation)
        : base($"[{errorCode}] {message}")
    {
        ErrorCode = errorCode;
        RemediationSteps = remediation;
    }
}
```

## Constitutional Compliance Checklist
Before implementing any feature, verify:
- [ ] Tests written first (TDD)
- [ ] 80%+ coverage achieved (100% for public APIs)
- [ ] Performance targets met (<1ms latency, >100K msg/s)
- [ ] Cross-platform compatibility verified
- [ ] Error messages are actionable
- [ ] Documentation is comprehensive
- [ ] Plugin architecture preserved
- [ ] Code quality standards met (SOLID, <20 lines/method, <10 complexity)

## Task Verification Protocol
Before marking any task as finished, verify:
- [ ] **Deliverable Exists**: All specified files/components have been created or modified
- [ ] **Requirements Met**: Implementation fulfills all specified task requirements
- [ ] **Build Success**: Code compiles without errors or warnings
- [ ] **Warnings Fixed Properly**: Any linting/build warnings were resolved at the source rather than hidden by suppression or config changes
- [ ] **Test Coverage**: Related tests pass and coverage meets constitutional standards
- [ ] **Documentation Updated**: Relevant documentation reflects changes made
- [ ] **Integration Verified**: Changes work correctly with existing codebase
- [ ] **Constitutional Compliance**: All constitutional principles are upheld
- [ ] **Quality Standards**: Code meets established quality and performance standards

### Verification Commands
```bash
# Verify build
dotnet build --no-restore --verbosity normal

# Verify tests
dotnet test --no-build --output Normal

# Verify coverage (if applicable)
dotnet test --project tests/HeroMessaging.Tests --filter-not-trait Category=Integration --coverlet --coverlet-output-format cobertura --no-build

# Verify file existence
ls -la [specified-file-path]

# Verify integration (context-dependent)
# Run relevant integration tests or manual validation
```
