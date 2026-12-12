using CsMesh.Analysis;
using CsMesh.Common;
using CsMesh.Models;
using Xunit;

namespace CsMesh.Tests;

/// <summary>
/// A DbSet links its context to the entity with a TypeUse edge, the same kind that links a type to
/// its members. The queries that expand a type into "everything it owns" read the kind alone, so the
/// entity was treated as a member of the context: whoever wrote <c>new Order()</c> was reported as a
/// caller of the context, and a path to the order was reported as a path to the context.
///
/// Every test also asserts the real caller of a real member, so an answer that lost the expansion
/// altogether cannot pass.
/// </summary>
public sealed class EntityEdgeSeedTests : IDisposable
{
    private const string Source = """
        namespace Demo;

        public class DbSet<T> { }
        public class DbContext { }

        public class Order { public int Id { get; set; } }

        public class ShopContext : DbContext
        {
            public DbSet<Order> Orders { get; set; } = null!;
            public int Save() => 1;
        }

        public static class OrderFactory { public static Order Make() => new Order(); }
        public static class Checkout { public static int Run(ShopContext context) => context.Save(); }
        """;

    private readonly string _root;
    private readonly string _file;
    private readonly Graph _graph;

    public EntityEdgeSeedTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "csmesh-entityseed-" + Guid.NewGuid().ToString("N")[..8]);
        _file = Path.Combine(_root, "src", "Data.cs");
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(_file, Source);
        _graph = Indexer.Build(_root);
        _graph.Freeze();

        // The edge under test must exist, or every assertion below would hold for the wrong reason.
        Assert.Contains(_graph.Edges, e => e.Note == "entity" &&
            e.From == Node("Demo.ShopContext").Id && e.To == Node("Demo.Order").Id);
    }

    private Node Node(string name) => _graph.Nodes.Single(n => n.Name == name);

    private static string Text(BudgetWriter w) => string.Join("\n", w.Lines);

    [Fact]
    public void Blast_radius_of_a_context_excludes_callers_of_its_entities()
    {
        var w = new BudgetWriter(4000);
        Assert.Equal(Exit.Ok, Queries.BlastRadius(_graph, Node("Demo.ShopContext"), 3, w, []));

        Assert.Contains("Checkout.Run", Text(w), StringComparison.Ordinal);
        Assert.DoesNotContain("OrderFactory.Make", Text(w), StringComparison.Ordinal);
    }

    [Fact]
    public void Context_impact_does_not_count_callers_of_its_entities()
    {
        var w = new BudgetWriter(4000);
        Assert.Equal(Exit.Ok, Queries.Context(_graph, Node("Demo.ShopContext"), 3, w, []));

        // Checkout.Run and the DbContext base; OrderFactory.Make would be a third.
        Assert.Contains("2 direct caller(s), 2 reachable member(s)", Text(w), StringComparison.Ordinal);
    }

    [Fact]
    public void Path_to_an_entity_is_not_a_path_to_the_context()
    {
        Assert.Equal(Exit.NotFound, Queries.Path(
            _graph, Node("Demo.OrderFactory.Make"), Node("Demo.ShopContext"), 12, new BudgetWriter(4000), []));
        Assert.Equal(Exit.Ok, Queries.Path(
            _graph, Node("Demo.Checkout.Run"), Node("Demo.ShopContext"), 12, new BudgetWriter(4000), []));
    }

    [RequiresGit]
    public void Diff_of_a_context_excludes_callers_of_its_entities()
    {
        Git("init -q");
        Git("config core.autocrlf false");
        Git("add src/Data.cs");
        Git("-c user.name=t -c user.email=t@example.invalid -c commit.gpgsign=false commit -q -m base");

        // The declaration line only: the changed symbol is the context type, not one of its members.
        File.WriteAllText(_file, Source.Replace("class ShopContext", "partial class ShopContext", StringComparison.Ordinal));

        var w = new BudgetWriter(4000);
        Assert.Equal(Exit.Ok, Queries.Diff(_graph, _root, "HEAD", 3, w, []));

        Assert.Contains("Checkout.Run", Text(w), StringComparison.Ordinal);
        Assert.DoesNotContain("OrderFactory.Make", Text(w), StringComparison.Ordinal);
    }

    private void Git(string arguments) =>
        Assert.True(GitTool.TryRun(_root, arguments, out _, out var error, out _), $"git {arguments}: {error}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp dir */ }
    }
}
