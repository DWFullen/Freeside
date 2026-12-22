namespace Freeside.Infrastructure.Tests;

// Kept apart from PostgresFixture.cs, which Freeside.Web.Tests also compiles: that project has no
// tests in this collection, and xunit.analyzers (xUnit1073) rejects an unused definition.
[CollectionDefinition(nameof(PostgresDatabase))]
public sealed class PostgresDatabase : ICollectionFixture<PostgresFixture>;
