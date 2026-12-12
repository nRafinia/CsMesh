using CsMesh.Common;
using CsMesh.Models;

namespace CsMesh.Analysis;

/// <summary>
/// Graph query algorithms for execution tracing, implementation lookups, blast radius analysis, and entrypoint discovery.
/// </summary>
public static partial class Queries
{
    /// <summary>
    /// Appends the confidence of an edge when it is not certain, so an agent can tell a compiler
    /// fact from a name match without asking for JSON.
    /// </summary>
    private static string Marker(Edge e)
    {
        var text = Marker(e.Kind, e.Note);
        if (e.Score >= 1.0) return text;

        var suffix = $"?{e.Score:0.00}{(e.Source != null ? " " + e.Source : "")}";
        return text.Length == 0 ? $"  [{suffix}]" : text[..^1] + " " + suffix + "]";
    }

    private static string Marker(EdgeKind k, string? note) => k switch
    {
        EdgeKind.Mediatr => note != null ? $"  [mediatr {note}]" : "  [mediatr]",
        EdgeKind.Interface => note == "di-bound" ? "  [impl, di-bound]" : "  [impl]",
        EdgeKind.Override => note == "di-bound" ? "  [override, di-bound]" : "  [override]",
        EdgeKind.Route => note != null ? $"  [route {note}]" : "  [route]",
        EdgeKind.Construct => "  [new]",
        EdgeKind.DiBinding => $"  [di:{note}]",
        _ => ""
    };

    private static string Relation(EdgeKind k) => k switch
    {
        EdgeKind.Mediatr => "mediatr",
        EdgeKind.Interface => "impl",
        EdgeKind.Override => "override",
        EdgeKind.Route => "route",
        EdgeKind.Construct => "new",
        EdgeKind.DiBinding => "di",
        _ => "call"
    };

    private static string Loc(Node n) => n.File.Length > 0 ? $"  {n.File}:{LineSpan(n)}" : "";

    /// <summary>
    /// The location suffix for a declaration: <c>start-end</c> when it spans more than one line,
    /// <c>start</c> when it does not. A graph written before <see cref="Node.EndLine"/> existed
    /// carries zero, so the fallback collapses the span to the start line rather than printing a
    /// range that ends before it begins.
    /// </summary>
    internal static string LineSpan(Node n) =>
        n.EndLine > n.Line ? $"{n.Line}-{n.EndLine}" : n.Line.ToString();

    private static string TagSuffix(Node n)
    {
        var interesting = n.Tags.Where(t =>
            t.StartsWith("http:") || t.StartsWith("route:") || t.StartsWith("endpoint:") || t == "handler" ||
            t == "dbcontext" || t == "consumer" || t == "validator" || t == "obsolete").ToList();
        return interesting.Count == 0 ? "" : "  {" + string.Join(" ", interesting) + "}";
    }

    private static bool IsStale(Node n, HashSet<string> dirty) => n.File.Length > 0 && dirty.Contains(n.File);

    private static string StaleTag(Node n, HashSet<string> dirty) => IsStale(n, dirty) ? "  [STALE]" : "";

    private static QueryRow Row(Node n, int depth, string relation, string? note, HashSet<string> dirty) => new()
    {
        Depth = depth,
        Symbol = n.Short,
        Kind = n.Kind,
        Relation = relation,
        Note = note,
        File = n.File.Length > 0 ? n.File : null,
        Line = n.Line,
        EndLine = n.EndLine > n.Line ? n.EndLine : n.Line,
        Stale = IsStale(n, dirty),
        Project = n.Project.Length > 0 ? n.Project : null,
        Tags = n.Tags.Count > 0 ? n.Tags : null
    };

    private static QueryRow Row(Node n, int depth, Edge e, HashSet<string> dirty)
    {
        var row = Row(n, depth, Relation(e.Kind), e.Note, dirty);
        row.Confidence = e.Confidence;
        row.Source = e.Source;
        row.Site = e.Site;
        return row;
    }

    /// <summary>Edges that represent "what runs next" rather than structure or ownership.</summary>
    private static bool IsFlow(Edge e) =>
        e.Kind is EdgeKind.Call or EdgeKind.Mediatr or EdgeKind.Interface
                or EdgeKind.Override or EdgeKind.Construct or EdgeKind.Route
        && e.Note != "prop";

    /// <summary>
    /// The edge from a type to something it declares. The note is part of the test, not decoration:
    /// a context's link to its DbSet entity is a TypeUse as well, and expanding a type by kind alone
    /// made the entity a member of the context, so the entity's callers were reported as its own.
    /// </summary>
    private static bool OwnsMember(Edge e) =>
        e.Kind == EdgeKind.TypeUse && e.Note is "member" or "ctor";

    /// <summary>
    /// Performs a forward call-graph walk tracing outbound invocations and indirection.
    /// </summary>
    public static int Trace(Graph g, Node start, int depth, BudgetWriter w, HashSet<string> dirty,
                            string? rerun = null)
    {
        // A node reached first at depth 5 must still be expanded when a shorter path reaches it,
        // otherwise whole branches of the tree silently disappear. onPath guards against cycles.
        var expandedAt = new Dictionary<int, int>();
        var onPath = new HashSet<int>();
        var emitted = 0;

        // Cost per level, so an overflow can name a depth that fits instead of telling the caller
        // to guess. An agent that has to try --depth 3, then --depth 2, has spent the round trips
        // the budget was meant to save.
        var costByLevel = new Dictionary<int, int>();

        w.Force($"{start.Short}{TagSuffix(start)}{Loc(start)}{StaleTag(start, dirty)}",
                Row(start, 0, "root", null, dirty));

        bool Walk(Node node, int level, string prefix)
        {
            if (level >= depth) return true;
            if (expandedAt.TryGetValue(node.Id, out var previous) && previous <= level) return true;
            if (!onPath.Add(node.Id)) return true;
            expandedAt[node.Id] = level;

            try
            {
                var edges = g.Out(node.Id)
                    .Where(IsFlow)
                    // A DiBinding is the container's own answer to "what runs". Matching only on
                    // the marker missed it, because a DiBinding edge notes its lifetime instead.
                    .OrderByDescending(e => e.Kind == EdgeKind.DiBinding || e.Note == "di-bound")
                    .ThenByDescending(e => e.Score)
                    .ThenBy(e => e.Kind == EdgeKind.Construct ? 1 : 0)
                    .ToList();

                foreach (var e in edges)
                {
                    var to = g.ById(e.To);
                    if (to == null) continue;
                    if (to.Kind == "type" && e.Kind == EdgeKind.Construct && level > 1) continue;

                    var site = ResolveHopSite(g, node, to, e);
                    var siteSuffix = FormatSite(site, to);
                    var line = $"{prefix}-> {to.Short}{Marker(e)}{TagSuffix(to)}{Loc(to)}{siteSuffix}{StaleTag(to, dirty)}";
                    var row = Row(to, level + 1, e, dirty);
                    if (site != null) row.Site = site.Value.Site;
                    if (!w.Add(line, row)) return false;

                    costByLevel[level + 1] = costByLevel.GetValueOrDefault(level + 1) + BudgetWriter.Estimate(line);
                    emitted++;
                    if (!Walk(to, level + 1, prefix + "  ")) return false;
                }

                return true;
            }
            finally
            {
                onPath.Remove(node.Id);
            }
        }

        var complete = Walk(start, 0, "  ");

        if (!complete)
        {
            var fits = DepthThatFits(costByLevel, w.Budget);
            var remedy = fits > 0
                ? (rerun != null ? $"re-run: {rerun} --depth {fits}" : $"re-run with --depth {fits}")
                : null;

            w.AddMarker(IncompleteMarker(w, remedy));
            return Exit.OverBudget;
        }

        if (emitted == 0) w.Force("  (no outgoing calls resolved in source)");

        return Exit.Ok;
    }

    /// <summary>
    /// The deepest level whose cumulative cost still fits the budget, leaving room for the header
    /// and the closing lines. Zero when nothing fits.
    /// </summary>
    private static int DepthThatFits(Dictionary<int, int> costByLevel, int budget)
    {
        var allowance = (int)(budget * 0.85);
        var running = 0;
        var best = 0;

        foreach (var level in costByLevel.Keys.Order())
        {
            running += costByLevel[level];
            if (running > allowance) break;
            best = level;
        }

        return best;
    }

    /// <summary>
    /// Finds all implementations of an interface or base type, ranking DI-bound registrations first.
    /// </summary>
    public static int Impl(Graph g, Node target, BudgetWriter w, HashSet<string> dirty)
    {
        // One implementation can arrive on two edges: the DiBinding written where it was
        // registered, and the Interface edge written where it was declared. Deduplicating on
        // arrival order kept whichever came first, which was the DiBinding -- and the DiBinding
        // carries the lifetime in its note, not the "di-bound" marker the sort below looks for.
        // The edge holding the ranking signal was the one being thrown away, so a registered class
        // only led the list when its score happened to tie with everything else and insertion order
        // broke the tie in its favour. Anything registered at less than full confidence -- a name
        // match, an assembly scan, a factory -- sorted below classes nobody registered at all.
        var impls = g.Out(target.Id)
            .Where(e => e.Kind is EdgeKind.Interface or EdgeKind.Override or EdgeKind.DiBinding)
            .GroupBy(e => e.To)
            .Select(x => x.OrderByDescending(e => e.Kind == EdgeKind.DiBinding).First())
            .ToList();

        if (impls.Count == 0)
        {
            w.Force($"{target.Short}: no implementations found in source.");
            return Exit.NotFound;
        }

        w.Force($"{target.Short}{Loc(target)}  -- {impls.Count} implementation(s)",
                Row(target, 0, "root", null, dirty));

        var shown = 0;
        foreach (var e in impls
                     .OrderByDescending(x => x.Kind == EdgeKind.DiBinding || x.Note == "di-bound")
                     .ThenBy(x => g.ById(x.To) is { } n && IsTest(n) ? 1 : 0)
                     .ThenByDescending(x => x.Score))
        {
            var to = g.ById(e.To);
            if (to == null) continue;

            var di = to.Tags.FirstOrDefault(t => t.StartsWith("di:"));
            var keyed = to.Tags.FirstOrDefault(t => t.StartsWith("keyed:"));
            var bound = e.Note == "di-bound" || di != null;

            var parts = new List<string>();
            if (bound) parts.Add(di ?? "di-bound");
            if (keyed != null) parts.Add(keyed);
            if (IsTest(to)) parts.Add("test");
            if (e.Score < 1.0) parts.Add($"?{e.Score:0.00}{(e.Source != null ? " " + e.Source : "")}");
            var mark = parts.Count == 0 ? "" : "  [" + string.Join(", ", parts) + "]";

            var row = Row(to, 1, e, dirty);
            row.Relation = e.Kind == EdgeKind.Override ? "override" : "impl";
            row.Note = e.Note ?? di;

            // Two locations, and both are wanted: where the class lives, and where it was wired.
            // Without the second, "now change the binding" starts with a grep.
            var wiring = WiringSite(g, target.Id, to.Id);
            row.Site = wiring;

            // Registering a type in the file that declares it is common; printing the path twice
            // on one line is noise, so only the line number survives.
            var site = FormatSite(wiring, to);

            if (!w.Add($"  {to.Short}{mark}{Loc(to)}{site}{StaleTag(to, dirty)}", row))
            {
                w.AddMarker(IncompleteMarker(w, "raise --budget, or query a narrower type", shown, impls.Count, "implementation(s)"));
                return Exit.OverBudget;
            }

            shown++;
        }

        return Exit.Ok;
    }

    /// <summary>
    /// Performs a reverse traversal to discover all direct and indirect callers affected by a member change,
    /// surfacing reachable entrypoints (routes, message handlers, consumers, background services).
    ///
    /// With <paramref name="writes"/> it answers the narrower question "where is this written": only
    /// sites whose member-access edge carries the Write bit, plus the writers reached through one
    /// reverse interface hop (see <see cref="BlastRadiusWrites"/>).
    /// </summary>
    public static int BlastRadius(Graph g, Node target, int depth, BudgetWriter w, HashSet<string> dirty,
                                  bool writes = false, ICollection<string>? hints = null)
    {
        if (writes) return BlastRadiusWrites(g, target, w, dirty, hints);
        // Confidence is carried along the path, not read off the last edge. A caller reached only
        // through a 0.70 dispatch is a 0.70 caller no matter how certain the remaining hops were,
        // and blast-radius is the worst place to overstate certainty: the person running it is
        // deciding what not to break.
        var seen = new HashSet<int>();
        var frontier = new List<Reach> { new(target, 0, 1.0, null) };

        if (target.Kind is "type" or "interface" or "enum")
        {
            foreach (var e in g.Out(target.Id).Where(OwnsMember))
            {
                var m = g.ById(e.To);
                if (m != null && seen.Add(m.Id)) frontier.Add(new Reach(m, 0, 1.0, null));
            }
        }

        var reached = ReverseWalk(g, frontier, depth, seen, out var entrypoints);

        var tests = reached.Where(r => IsTest(r.Node)).ToList();
        var weakest = reached.Select(r => r.Score).DefaultIfEmpty(1.0).Min();

        // How far the change spreads across assemblies says more about its size than forty type
        // names do, and costs one line.
        var projects = reached
            .Where(r => r.Node.Project.Length > 0)
            .GroupBy(r => r.Node.Project, StringComparer.Ordinal)
            .OrderByDescending(x => x.Count())
            .ToList();

        // Production callers first. A test calling a member is a real caller, but it is not the
        // thing that breaks in production, and mixing the two buries the answer.
        var direct = reached.Where(r => r.Level == 1).ToList();
        var directProduction = direct.Where(r => !IsTest(r.Node)).ToList();
        var directTests = direct.Where(r => IsTest(r.Node)).ToList();

        // Group by the owning type id, not by a string: two types with the same simple name in
        // different namespaces are two types.
        var indirect = reached.Where(r => r.Level > 1)
            .Select(r => r.Node.Short.Contains('.') ? r.Node.Short[..r.Node.Short.LastIndexOf('.')] : r.Node.Short)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // Every line is built before any is written, so an overflow can price the rows it never
        // reached. The old marker measured only the first refusal, so "raise --budget to N" named a
        // budget that still overflowed: N was a lower bound, not the size of the answer. The
        // forced headers are in this list too, because they spend content room exactly as the rows do.
        var lines = new List<(string Text, QueryRow? Row, bool Forced, int NodeId)>();
        lines.Add(($"{target.Short}{Loc(target)}{StaleTag(target, dirty)}",
                   Row(target, 0, "root", null, dirty), true, -1));
        lines.Add(($"reached by {reached.Count} member(s), {entrypoints.Count} entrypoint(s), {tests.Count} test(s)",
                   null, true, -1));

        if (projects.Count > 1)
        {
            lines.Add(("across " + projects.Count + " project(s): " +
                       string.Join("  ", projects.Take(6).Select(p => $"{p.Key} ({p.Count()})")), null, true, -1));
        }

        if (entrypoints.Count > 0)
        {
            lines.Add(("entrypoints:", null, true, -1));
            foreach (var ep in entrypoints.Take(30)) AddReach(ep, "entrypoint", TagSuffix(ep.Node));
        }

        if (directProduction.Count > 0)
        {
            lines.Add(("direct callers:", null, true, -1));
            foreach (var d in directProduction) AddReach(d, "direct-caller", "");
        }

        if (directTests.Count > 0)
        {
            lines.Add(("direct callers (tests):", null, true, -1));
            foreach (var d in directTests) AddReach(d, "direct-caller-test", "");
        }

        if (indirect.Count > 0)
        {
            lines.Add(("indirect (types): " + string.Join(", ", indirect.Take(25)), null, false, -1));
        }

        if (weakest < Edge.TrustThreshold)
        {
            lines.Add(($"weakest path into this set: {weakest:0.00}. Rows marked ?score are inferred, not read off a symbol.",
                       null, true, -1));
        }

        var shown = new HashSet<int>();
        foreach (var (text, row, forced, nodeId) in lines)
        {
            if (forced)
            {
                w.Force(text, row);
                continue;
            }

            if (!w.Add(text, row))
            {
                var fit = FittingBudget(w, lines.Select(l => l.Text));
                w.AddMarker(IncompleteMarker(w, null, shown.Count, reached.Count, "reached member(s)", fit));
                return Exit.OverBudget;
            }

            if (nodeId >= 0) shown.Add(nodeId);
        }

        return Exit.Ok;

        void AddReach(Reach r, string relation, string tags)
        {
            var mark = r.Score < 1.0
                ? $"  [?{r.Score:0.00}{(r.Source != null ? " " + r.Source : "")}]"
                : "";

            var row = Row(r.Node, r.Level, relation, null, dirty);
            if (r.Score < 1.0)
            {
                row.Confidence = r.Score;
                row.Source = r.Source;
            }

            lines.Add(($"  {r.Node.Short}{mark}{tags}{Loc(r.Node)}{StaleTag(r.Node, dirty)}", row, false, r.Node.Id));
        }
    }

    /// <summary>One node reached during a reverse walk, with the weakest edge on the way to it.</summary>
    private readonly record struct Reach(Node Node, int Level, double Score, string? Source, Edge? Edge = null);

    /// <summary>
    /// The reverse walk shared by blast-radius and context's CALLED BY. The caller seeds the level-0
    /// frontier -- the target plus the nodes whose callers are wanted -- and the seen set holding
    /// those seeds; this expands outward one level at a time, keeping the weakest edge on each path.
    /// Sharing the loop is what keeps the two answers from drifting: CALLED BY is blast-radius at
    /// depth 1, not a second traversal that can disagree with it.
    /// </summary>
    private static List<Reach> ReverseWalk(Graph g, List<Reach> frontier, int depth, HashSet<int> seen,
                                           out List<Reach> entrypoints)
    {
        var reached = new List<Reach>();
        entrypoints = [];

        while (frontier.Count > 0)
        {
            var next = new List<Reach>();
            foreach (var reach in frontier)
            {
                if (reach.Level >= depth) continue;
                foreach (var e in g.In(reach.Node.Id))
                {
                    if (e.Kind == EdgeKind.TypeUse) continue;
                    var from = g.ById(e.From);
                    if (from == null || !seen.Add(from.Id)) continue;

                    var score = Math.Min(reach.Score, e.Score);
                    var source = e.Score < reach.Score ? e.Source : reach.Source;
                    var hop = new Reach(from, reach.Level + 1, score, source, e);

                    reached.Add(hop);
                    if (IsEntrypoint(from)) entrypoints.Add(hop);
                    next.Add(hop);
                }
            }
            frontier = next;
        }

        return reached;
    }

    /// <summary>
    /// Direct callers of every member of <paramref name="target"/>, for context's CALLED BY.
    ///
    /// Seeded with the members themselves -- constructors included, nested types excluded -- then
    /// walked by the same reverse step blast-radius uses, so the section shows what a consumer
    /// actually calls rather than only who news up the type. A caller that calls two members is one
    /// node; a caller declared inside the target (or a type nested in it) is the target's own wiring,
    /// not a consumer, and is dropped.
    /// </summary>
    private static List<Reach> DirectCallers(Graph g, Node target)
    {
        var seen = new HashSet<int>();
        var frontier = new List<Reach> { new(target, 0, 1.0, null) };

        if (target.Kind is "type" or "interface" or "enum")
        {
            foreach (var e in g.Out(target.Id).Where(OwnsMember))
            {
                var m = g.ById(e.To);
                if (m != null && seen.Add(m.Id)) frontier.Add(new Reach(m, 0, 1.0, null));
            }
        }

        return ReverseWalk(g, frontier, 1, seen, out _)
            .Where(r => r.Level == 1)
            .Where(r => !IsDeclaredInside(g, r.Node, target))
            .DistinctBy(r => r.Node.Key)
            // Production callers first, tests last: a test is a real caller but not what breaks in
            // production, and with a budget this list can be long enough that the test names would
            // otherwise be the only ones that fit.
            .OrderBy(r => IsTest(r.Node) ? 1 : 0)
            .ToList();
    }

    /// <summary>The direct-caller nodes for a type, for callers that need identity rather than rows.</summary>
    internal static List<Node> DirectCallerNodes(Graph g, Node target) =>
        DirectCallers(g, target).Select(r => r.Node).ToList();

    /// <summary>
    /// True when <paramref name="caller"/> is declared in <paramref name="typeNode"/> or in a type
    /// nested within it. The owner comes from the member's own owner edge; nesting is decided on the
    /// fully-qualified type name, so a same-named type in another namespace is not mistaken for a
    /// nested one.
    /// </summary>
    private static bool IsDeclaredInside(Graph g, Node caller, Node typeNode)
    {
        if (caller.Id == typeNode.Id) return true;

        var ownerId = DeclaringTypeId(g, caller);
        if (ownerId == null) return false;
        if (ownerId.Value == typeNode.Id) return true;

        var owner = g.ById(ownerId.Value);
        if (owner == null) return false;

        var ownerName = TypeFqn(owner);
        var targetName = TypeFqn(typeNode);
        return ownerName.Length > targetName.Length
            && ownerName.StartsWith(targetName, StringComparison.Ordinal)
            && ownerName[targetName.Length] == '.';
    }

    /// <summary>The fully-qualified type name from a type node's key, falling back to its display name.</summary>
    private static string TypeFqn(Node typeNode)
    {
        var parts = typeNode.Key.Split('|');
        return parts.Length >= 2 ? parts[^2] : typeNode.Name;
    }

    /// <summary>
    /// The --writes form: the sites that write the target, not the sites that read it. A write
    /// through an interface-typed reference resolves to the interface member, not to this
    /// implementation's node, so one reverse Interface hop pulls those writers in and marks them
    /// via-interface. Without that hop a caller writing through the interface would be missing
    /// from the answer even though it is exactly the writer the caller is looking for.
    ///
    /// Deliberately one hop and one level: a write-only walk that kept going would collect the
    /// callers of the writers, which is the ordinary blast radius and not what --writes asks for.
    /// </summary>
    private static int BlastRadiusWrites(Graph g, Node target, BudgetWriter w, HashSet<string> dirty,
                                         ICollection<string>? hints)
    {
        var seen = new HashSet<int> { target.Id };
        var writers = new List<(Node Node, bool ViaInterface)>();

        void Add(Node owner, bool via)
        {
            if (seen.Add(owner.Id)) writers.Add((owner, via));
        }

        foreach (var e in g.In(target.Id))
            if (e.Kind == EdgeKind.Call && HasWrite(e) && g.ById(e.From) is { } owner)
                Add(owner, via: false);

        foreach (var e in g.In(target.Id).Where(x => x.Kind == EdgeKind.Interface))
            if (g.ById(e.From) is { } iface)
                foreach (var we in g.In(iface.Id))
                    if (we.Kind == EdgeKind.Call && HasWrite(we) && g.ById(we.From) is { } owner)
                        Add(owner, via: true);

        // An event's += / -= edges are Subscribe, not Write, so --writes has no rows to show for it.
        // Say so and name the command that does show its subscribers, rather than an empty list that
        // reads like "nothing ever touches this".
        if (writers.Count == 0 && target.Kind == "event" &&
            g.In(target.Id).Any(e => e.Role is { } role && (role & EdgeRole.Subscribe) != 0))
        {
            hints?.Add($"an event's += / -= edges are subscribes, not writes. "
                     + $"run: csmesh blast-radius {target.Short}");
        }

        // Two writers can share a short display name -- Writer.Save in two namespaces -- and two
        // identical-looking rows would be worse than one. When that happens, both show the
        // containing-type-qualified name so the caller can tell them apart.
        var ambiguous = writers
            .GroupBy(x => x.Node.Short, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        // Built first, like the ordinary blast radius, so an overflow can price the rows it never
        // reached and name a budget that seats them all.
        var lines = new List<(string Text, QueryRow? Row, bool Forced, int NodeId)>
        {
            ($"{target.Short}{Loc(target)}{StaleTag(target, dirty)}", Row(target, 0, "root", null, dirty), true, -1),
            ($"written by {writers.Count} writer(s)", null, true, -1)
        };

        foreach (var (node, via) in writers
            .OrderBy(x => IsTest(x.Node) ? 1 : 0)
            .ThenBy(x => x.Node.Short, StringComparer.Ordinal))
        {
            var display = ambiguous.Contains(node.Short) ? node.Name : node.Short;
            var marker = via ? "  [via-interface]" : "";
            var row = Row(node, 1, "writer", via ? "via-interface" : null, dirty);
            lines.Add(($"  {display}{marker}{Loc(node)}{StaleTag(node, dirty)}", row, false, node.Id));
        }

        var shown = new HashSet<int>();
        foreach (var (text, row, forced, nodeId) in lines)
        {
            if (forced)
            {
                w.Force(text, row);
                continue;
            }

            if (!w.Add(text, row))
            {
                var fit = FittingBudget(w, lines.Select(l => l.Text));
                w.AddMarker(IncompleteMarker(w, null, shown.Count, writers.Count, "writer(s)", fit));
                return Exit.OverBudget;
            }

            shown.Add(nodeId);
        }

        return Exit.Ok;
    }

    /// <summary>True when a member-access edge carries the Write bit.</summary>
    private static bool HasWrite(Edge e) => e.Role is { } role && (role & EdgeRole.Write) != 0;

    internal static bool IsTest(Node n) => n.Tags.Contains("test");

    /// <summary>Where the container was told about this pair, if anywhere.</summary>
    private static string? WiringSite(Graph g, int serviceId, int implementationId) =>
        g.Out(serviceId)
            .FirstOrDefault(e => e.Kind == EdgeKind.DiBinding && e.To == implementationId && e.Site != null)?
            .Site;

    /// <summary>
    /// Formats a wiring or dispatch site for output, shortening to line-only when it lives
    /// in the target's own file.
    /// </summary>
    internal static string FormatSite(string? site, Node target) =>
        site == null ? ""
            : !string.IsNullOrEmpty(target.File) && site.StartsWith(target.File + ":", StringComparison.OrdinalIgnoreCase)
                ? $"  @ line {site[(target.File.Length + 1)..]}"
                : $"  @ {site}";

    /// <summary>
    /// Identifies the declaring type node id for a symbol (or the symbol itself if already a type).
    ///
    /// An explicit owner edge is the common case. The name fallback exists for a member kind the
    /// declaration pass never links -- a node created by a reference rather than a declaration --
    /// and it qualifies on the member's fully-qualified <see cref="Node.Name"/>, not its
    /// <see cref="Node.Short"/>. Short is enclosing-type-relative, so `A.Widget.Changed` and
    /// `B.Widget.Changed` are both "Widget.Changed" and a Short match cannot tell them apart.
    ///
    /// When the qualified prefix still matches more than one type it returns null rather than the
    /// first: a miss is recoverable, a confidently wrong owner is not.
    ///
    /// Public only to the test assembly, which constructs the collision cases directly -- the
    /// declaration pass gives every declared member an owner edge, so the fallback cannot be
    /// reached through an ordinary index.
    /// </summary>
    internal static int? DeclaringTypeId(Graph g, Node n)
    {
        if (n.Kind is "interface" or "type" or "enum" or "struct") return n.Id;

        var ownerEdge = g.In(n.Id).FirstOrDefault(OwnsMember);
        if (ownerEdge != null) return ownerEdge.From;

        var dot = n.Name.LastIndexOf('.');
        if (dot <= 0) return null;

        var ownerName = n.Name[..dot];
        var matches = g.Nodes
            .Where(x => (x.Kind is "interface" or "type" or "enum" or "struct") && x.Name == ownerName)
            .ToList();

        return matches.Count == 1 ? matches[0].Id : null;
    }

    /// <summary>
    /// Site information resolved for a hop.
    /// </summary>
    internal readonly record struct HopSite(string Site, int MatchingBindings, int TotalBindings, double Score, string? Source);

    internal static string FormatSite(HopSite? hop, Node target)
    {
        if (hop == null) return "";
        var baseSite = FormatSite(hop.Value.Site, target);
        if (string.IsNullOrEmpty(baseSite)) return "";

        var parts = new List<string>();
        if (hop.Value.Score < Edge.TrustThreshold)
        {
            parts.Add($"?{hop.Value.Score:0.00}{(hop.Value.Source != null ? " " + hop.Value.Source : "")}");
        }
        if (hop.Value.TotalBindings > 1)
        {
            parts.Add($"({hop.Value.MatchingBindings} of {hop.Value.TotalBindings} bindings)");
        }

        return parts.Count > 0 ? $"{baseSite} {string.Join(" ", parts)}" : baseSite;
    }

    /// <summary>
    /// Resolves the wiring or invocation site for a hop. Hops carrying a site directly report it.
    /// Interface and override hops resolve it via sibling DiBinding lookup on the enclosing types.
    /// </summary>
    internal static HopSite? ResolveHopSite(Graph g, Node from, Node to, Edge edge)
    {
        if (edge.Site != null)
        {
            return new HopSite(edge.Site, 1, 1, 1.0, null);
        }

        if (edge.Kind is EdgeKind.Interface or EdgeKind.Override)
        {
            var serviceId = DeclaringTypeId(g, from);
            var implId = DeclaringTypeId(g, to);
            if (serviceId == null || implId == null) return null;

            var allBindings = g.Out(serviceId.Value)
                .Where(e => e.Kind == EdgeKind.DiBinding && e.Site != null)
                .ToList();

            var targetBindings = allBindings
                .Where(e => e.To == implId.Value)
                .ToList();

            if (targetBindings.Count == 0) return null;

            // Highest score wins because every candidate here points at the same implementation:
            // these are one wiring path detected more than once at different confidence, not two
            // competing destinations. The best-evidenced registration is the one to print; the
            // count that goes out beside it is what tells the reader the pair was seen N times.
            var chosen = targetBindings.OrderByDescending(b => b.Score).First();
            return new HopSite(chosen.Site!, targetBindings.Count, allBindings.Count, chosen.Score, chosen.Source);
        }

        return null;
    }

    /// <summary>
    /// Above this a fitting budget is not offered. A budget that seats the whole answer is only
    /// useful while the answer is something a reader will scan; past this the right move is to
    /// narrow the question (--depth/--under), which is also what the installed skill says instead of
    /// raising --budget to a huge number.
    /// </summary>
    private const int BudgetSuggestionCeiling = 4000;

    /// <summary>
    /// The line a truncated answer ends with, emitted through <see cref="BudgetWriter.AddMarker"/>
    /// so it lands inside the budget it reports on.
    ///
    /// "nearly complete" is reserved for the one case where it was ever true: no content row was
    /// refused, so the answer itself fit and only the closing line lacked room. Once a content row
    /// was refused against the content cap, saying "nearly complete" hid the fact that the answer
    /// stopped early -- it printed while dozens of rows were missing -- so the marker states how many
    /// rows of a known total were shown instead. The suggested budget is <paramref name="fitBudget"/>,
    /// measured by the caller from every pending row, and is printed only when it fits the whole
    /// answer and sits under <see cref="BudgetSuggestionCeiling"/>; otherwise the caller's remedy
    /// stands, or the default is to narrow rather than to spend more. Bounded to 150 characters, so
    /// it always fits the completion reserve.
    /// </summary>
    internal static string IncompleteMarker(
        BudgetWriter w,
        string? remedy = null,
        int shown = -1,
        int total = 0,
        string? unit = null,
        int? fitBudget = null)
    {
        var advice = remedy
            ?? (fitBudget is int fit && fit <= BudgetSuggestionCeiling
                ? $"raise --budget to {fit}"
                : "narrow with --depth 1 or --under <path>");

        var text = !w.Overflowed
            ? $"INCOMPLETE: nearly complete -- the answer fit; the completion marker needed more room. {advice}"
            : total > 0 && shown >= 0
                ? $"INCOMPLETE: {shown} of {total} {unit ?? "row(s)"} shown. {advice}"
                : $"INCOMPLETE: much larger than {w.Budget}. {advice}";

        return text.Length <= 150 ? text : text[..147] + "...";
    }

    /// <summary>
    /// The budget that seats every line a query is about to emit, completion marker and opening
    /// notes included. A caller that has built all its rows passes them here so the overflow marker
    /// can name a re-run that actually completes, instead of the lower bound a first refusal
    /// measures -- the "raise --budget to N" that still overflowed at N.
    /// </summary>
    private static int FittingBudget(BudgetWriter w, IEnumerable<string> lines) =>
        lines.Sum(BudgetWriter.Estimate) + w.OpeningReserve + w.MarkerReserve + 10;

    private static bool IsEntrypoint(Node n) =>
        n.Tags.Any(t => t.StartsWith("http:") || t.StartsWith("endpoint:") || t is "handler" or "consumer" or "hosted" or "action");

    public static int Entrypoints(Graph g, string? filter, string? under, BudgetWriter w, HashSet<string> dirty)
    {
        var eps = g.Nodes.Where(IsEntrypoint)
            .Where(n => Under(n, under))
            .Where(n => filter == null || n.Short.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        n.Tags.Any(t => t.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (eps.Count == 0)
        {
            w.Force("no entrypoints matched.");
            return Exit.NotFound;
        }

        w.Force($"{eps.Count} entrypoint(s)");
        var shown = 0;
        foreach (var ep in eps)
        {
            if (!w.Add($"  {ep.Short}{TagSuffix(ep)}{Loc(ep)}{StaleTag(ep, dirty)}",
                       Row(ep, 0, "entrypoint", null, dirty)))
            {
                w.AddMarker(IncompleteMarker(w, "filter with a substring argument", shown, eps.Count, "entrypoint(s)"));
                return Exit.OverBudget;
            }

            shown++;
        }

        return Exit.Ok;
    }
}
