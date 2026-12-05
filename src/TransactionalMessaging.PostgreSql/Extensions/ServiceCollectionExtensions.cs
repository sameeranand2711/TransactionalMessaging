using Microsoft.Extensions.DependencyInjection.Extensions;
using TransactionalMessaging.Core.Abstractions;
using TransactionalMessaging.Core.Options;
using TransactionalMessaging.Core.Validation;
using TransactionalMessaging.PostgreSql.Inbox;
using TransactionalMessaging.PostgreSql.Outbox;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering PostgreSQL provider services.
/// </summary>
public static class PostgreSqlTransactionalMessagingExtensions
{
    /// <summary>
    /// Adds PostgreSQL stores for TransactionalMessaging.
    /// </summary>
    public static IServiceCollection AddPostgreSqlTransactionalMessaging(
        this IServiceCollection services,
        string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        services.TryAddSingleton<IOutboxStore>(sp =>
            new PostgreSqlOutboxStore(
                connectionString,
                sp.GetService<MessageValidator>() ?? new MessageValidator(new MessageOptions())));
        services.TryAddSingleton<IInboxStore>(sp => new PostgreSqlInboxStore(connectionString));

        return services;
    }

    /// <summary>
    /// Adds PostgreSQL stores to the TransactionalMessaging builder.
    /// </summary>
    public static TransactionalMessagingBuilder UsePostgreSql(
        this TransactionalMessagingBuilder builder,
        string connectionString)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddPostgreSqlTransactionalMessaging(connectionString);
        return builder;
    }
}
