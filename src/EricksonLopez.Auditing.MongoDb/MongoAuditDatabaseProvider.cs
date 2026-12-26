// Copyright © Erickson Lopez. MIT License.
using System;
using MongoDB.Driver;

namespace EricksonLopez.Auditing.MongoDb;

/// <summary>Provides a scoped factory wrapper resolving the configured <see cref="IMongoDatabase"/> for <see cref="MongoAuditStore"/> without clobbering unrelated <see cref="IMongoDatabase"/> registrations.</summary>
public sealed class MongoAuditDatabaseProvider
{
    private readonly Func<IServiceProvider, IMongoDatabase> _databaseFactory;

    /// <summary>Initializes a new instance of the <see cref="MongoAuditDatabaseProvider"/> class.</summary>
    /// <param name="databaseFactory">The delegate resolving the target <see cref="IMongoDatabase"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="databaseFactory"/> is <see langword="null"/>.</exception>
    public MongoAuditDatabaseProvider(Func<IServiceProvider, IMongoDatabase> databaseFactory)
    {
        _databaseFactory = databaseFactory ?? throw new ArgumentNullException(nameof(databaseFactory));
    }

    /// <summary>Resolves the <see cref="IMongoDatabase"/> instance using the provided <see cref="IServiceProvider"/>.</summary>
    /// <param name="serviceProvider">The application service provider.</param>
    /// <returns>The resolved <see cref="IMongoDatabase"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="serviceProvider"/> is <see langword="null"/>.</exception>
    public IMongoDatabase GetDatabase(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        return _databaseFactory(serviceProvider);
    }
}
