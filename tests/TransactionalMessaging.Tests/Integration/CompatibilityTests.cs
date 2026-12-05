using System.Reflection;
using TransactionalMessaging.Core.Abstractions;
using TransactionalMessaging.Hosting;

namespace TransactionalMessaging.Tests.Integration;

public class CompatibilityTests
{
    [Fact]
    public void AggregateAssembly_ForwardsAllComponentPublicTypes()
    {
        var aggregate = Assembly.Load("TransactionalMessaging");
        var componentTypes = typeof(IOutboxStore).Assembly.GetExportedTypes()
            .Concat(typeof(OutboxDispatcher).Assembly.GetExportedTypes())
            .ToHashSet();

        Assert.True(componentTypes.SetEquals(aggregate.GetForwardedTypes()));
        Assert.Empty(aggregate.GetTypes());
    }

    [Theory]
    [MemberData(nameof(PublicComponentTypes))]
    public void LegacyAssemblyQualifiedName_ResolvesToComponentType(Type componentType)
    {
        var resolved = Type.GetType($"{componentType.FullName}, TransactionalMessaging", throwOnError: true);

        Assert.Same(componentType, resolved);
    }

    public static IEnumerable<object[]> PublicComponentTypes() =>
        typeof(IOutboxStore).Assembly.GetExportedTypes()
            .Concat(typeof(OutboxDispatcher).Assembly.GetExportedTypes())
            .Select(type => new object[] { type });
}
