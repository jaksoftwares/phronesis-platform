namespace Phronesis.Api.Tests.Infrastructure;

/// <summary>
/// Test classes that change rows in the shared test database (flags, roles, users) join this collection
/// so they run one after another instead of racing each other.
/// </summary>
[CollectionDefinition(nameof(SharedDatabase))]
public sealed class SharedDatabase;
