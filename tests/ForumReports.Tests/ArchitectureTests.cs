using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Accounts.Api;
using BuildingBlocks.Messaging;
using Moderation.Api;
using Posts.Api;
using Reports.Api;

namespace ForumReports.Tests;

public class ArchitectureTests
{
    private static readonly Assembly[] Services =
    [
        typeof(AccountsApiMarker).Assembly,
        typeof(PostsApiMarker).Assembly,
        typeof(ReportsApiMarker).Assembly,
        typeof(ModerationApiMarker).Assembly,
    ];

    private static readonly HashSet<string> ServiceNames = Services.Select(a => a.GetName().Name!).ToHashSet();
    private static readonly HashSet<string> CoreNames = ServiceNames.Select(CoreName).ToHashSet();

    private static string CoreName(string service) => service.Replace(".Api", ".Core", StringComparison.Ordinal);

    public static TheoryData<string> ServiceAssemblies => new(ServiceNames);

    [Theory]
    [MemberData(nameof(ServiceAssemblies))]
    public void A_service_does_not_reference_another_service(string service)
    {
        var references = Load(service).GetReferencedAssemblies().Select(r => r.Name!);

        Assert.Contains(CoreName(service), references);
        var other = references.Where(r => ServiceNames.Contains(r) ||
            (CoreNames.Contains(r) && r != CoreName(service))).ToArray();
        Assert.True(other.Length == 0,
            $"{service} references {string.Join(", ", other)}. Services share only BuildingBlocks; " +
            "keep a local copy of another service's data, fed by its events (AGENTS.md rule 1).");
    }

    [Theory]
    [MemberData(nameof(ServiceAssemblies))]
    public void Core_depends_only_on_runtime_libraries(string service)
    {
        var core = Assembly.Load(CoreName(service));
        Assert.All(core.GetReferencedAssemblies(), reference =>
        {
            Assert.StartsWith("System.", reference.Name!);
            Assert.False(reference.Name!.StartsWith("System.Net", StringComparison.Ordinal), reference.FullName);
        });
    }

    [Fact]
    public void BuildingBlocks_does_not_reference_a_service()
    {
        var references = typeof(ForumTopology).Assembly.GetReferencedAssemblies().Select(r => r.Name!);

        Assert.DoesNotContain(references, ServiceNames.Contains);
        Assert.DoesNotContain(references, CoreNames.Contains);
    }

    [Theory]
    [MemberData(nameof(ServiceAssemblies))]
    public void Only_moderation_makes_http_calls(string service)
    {
        // Moderation calls the external model endpoint, never another service.
        if (service == typeof(ModerationApiMarker).Assembly.GetName().Name)
        {
            return;
        }

        Assert.True(!UsedTypes(service).Contains("System.Net.Http.HttpClient"),
            $"{service} uses HttpClient. Services never call each other over HTTP (AGENTS.md rule 1).");
    }

    [Theory]
    [MemberData(nameof(ServiceAssemblies))]
    public void A_service_publishes_only_through_the_outbox(string service)
    {
        // PublishAsync is inherited from IMessageBus, so inspect injected dependencies.
        var dependencies = Load(service).GetTypes()
            .SelectMany(t => t.GetMembers(BindingFlags.Instance | BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .OfType<MethodBase>()
            .SelectMany(method => method.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .Where(type => typeof(Wolverine.IMessageBus).IsAssignableFrom(type))
            .ToArray();
        Assert.NotEmpty(dependencies);
        Assert.All(dependencies, type => Assert.True(type.IsGenericType &&
            type.GetGenericTypeDefinition() == typeof(Wolverine.EntityFrameworkCore.IDbContextOutbox<>),
            $"{service} injects {type} outside its transactional outbox."));
    }

    private static Assembly Load(string name) => Services.Single(a => a.GetName().Name == name);

    /// <summary>Full names of every type the assembly refers to, read from its metadata.</summary>
    private static HashSet<string> UsedTypes(string service)
    {
        using var stream = File.OpenRead(Load(service).Location);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return metadata.TypeReferences
            .Select(handle => metadata.GetTypeReference(handle))
            .Select(type => metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name))
            .ToHashSet();
    }
}
