namespace HeroMessaging.Tests.Shared;

/// <summary>
/// Digest-pinned container images for Testcontainers integration fixtures.
/// </summary>
internal static class TestContainerImages
{
    public const string PostgreSql = "postgres:17-alpine@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325";
    public const string SqlServer = "mcr.microsoft.com/mssql/server:2022-latest@sha256:f30bcdd9ede0bc9edcea5423ce88a9aa1d67dd9ff91d0fd69b137a902b27acbb";
    public const string RabbitMq = "rabbitmq:3.13-management-alpine@sha256:606d8c0d6b3c18d1da9afc53bc7cdb2a8d5486df91b5a9830e9e07626c9ae281";
}
