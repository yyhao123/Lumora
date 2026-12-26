namespace Shiguang.Core.Entities;

/// <summary>
/// One directory's place in the normalized tree: the effective
/// parent (null = top level), the root ancestor that owns the AI
/// grant and the <see cref="DirectoryKind"/>, the depth (top = 1,
/// max <see cref="DirectoryTree.MaxDepth"/>), the root kind, and the
/// display path ("文档/STM32/笔记").
/// </summary>
public sealed record DirectoryTreeNode(
    Guid Id, Guid? ParentId, Guid RootId, int Depth, DirectoryKind Kind, string Path);

/// <summary>
/// Nested-directory tree rules (schema v23): at most three levels,
/// the life diary never has children and is never a child, a
/// subdirectory's kind is its root's kind.
///
/// <see cref="Normalize"/> is the single read-path normalization
/// shared by the directory repository (List/Get, entry-count
/// rollup) and the AI action service (grant lookup by root). The
/// stored / synced parent pointer is a plain last-writer-wins field,
/// so concurrent moves on two devices can merge into shapes no
/// single device would have allowed: a parent that does not exist
/// (not yet synced, or deleted), a cycle (A under B on one device,
/// B under A on the other), or a chain deeper than three levels.
/// Normalization is a pure function of the directory set — same set
/// in, same tree out, whatever order sync delivered the rows — so
/// every device reads the same tree without rewriting stored rows:
///
/// - orphan (parent missing/deleted, pointing at the life diary,
///   or self-reference) reads as top level;
/// - a cycle is broken at its smallest node (GUID string order,
///   ordinal), which reads as top level; the rest of the cycle
///   keeps its parent pointers and hangs under it;
/// - a node deeper than <see cref="MaxDepth"/> in the
///   orphan/cycle-normalized tree reads as top level (its
///   descendants are deeper still, so they do too).
///
/// Deleted directories are not part of the tree: pass live rows
/// only (rows with <see cref="DiaryDirectory.DeletedAt"/> set are
/// ignored, which is what makes their children orphans).
/// </summary>
public static class DirectoryTree
{
    /// <summary>Maximum nesting depth; the top level is depth 1.</summary>
    public const int MaxDepth = 3;

    public static IReadOnlyDictionary<Guid, DirectoryTreeNode> Normalize(
        IReadOnlyCollection<DiaryDirectory> directories)
    {
        ArgumentNullException.ThrowIfNull(directories);

        var byId = new Dictionary<Guid, DiaryDirectory>();
        foreach (var directory in directories)
        {
            if (directory.DeletedAt is null)
            {
                byId.TryAdd(directory.Id, directory);
            }
        }

        // Raw parent pointers, with the always-invalid ones dropped:
        // the life diary is never a child and never a parent, a
        // directory is never its own parent, and a parent that is
        // not a live directory makes the node an orphan (top level).
        var parent = new Dictionary<Guid, Guid?>(byId.Count);
        foreach (var directory in byId.Values)
        {
            parent[directory.Id] =
                directory.Id != DirectoryDefaults.LifeDiaryId
                && directory.ParentId is { } parentId
                && parentId != directory.Id
                && parentId != DirectoryDefaults.LifeDiaryId
                && byId.ContainsKey(parentId)
                    ? parentId
                    : null;
        }

        BreakCycles(parent);
        PromoteOverDeep(parent);

        var result = new Dictionary<Guid, DirectoryTreeNode>(byId.Count);
        foreach (var id in byId.Keys)
        {
            // Walk to the root collecting the path; the parent map
            // is acyclic and at most MaxDepth deep by now.
            var chain = new List<Guid>();
            for (Guid? current = id; current is { } nodeId; current = parent[nodeId])
            {
                chain.Add(nodeId);
            }

            chain.Reverse();
            var rootId = chain[0];
            result[id] = new DirectoryTreeNode(
                id,
                parent[id],
                rootId,
                chain.Count,
                // The life diary is a diary directory by definition,
                // whatever a stray stored/synced kind claims.
                rootId == DirectoryDefaults.LifeDiaryId
                    ? DirectoryKind.Diary
                    : byId[rootId].Kind,
                string.Join("/", chain.Select(nodeId => byId[nodeId].Name)));
        }

        return result;
    }

    /// <summary>Direct children of each node in the normalized tree (only nodes with children appear).</summary>
    public static IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> ChildrenOf(
        IReadOnlyDictionary<Guid, DirectoryTreeNode> tree)
    {
        var children = new Dictionary<Guid, List<Guid>>();
        foreach (var node in tree.Values)
        {
            if (node.ParentId is { } parentId)
            {
                if (!children.TryGetValue(parentId, out var list))
                {
                    children[parentId] = list = [];
                }

                list.Add(node.Id);
            }
        }

        return children.ToDictionary(
            pair => pair.Key, pair => (IReadOnlyList<Guid>)pair.Value);
    }

    /// <summary>The node itself plus every descendant in the normalized tree.</summary>
    public static IReadOnlySet<Guid> SubtreeIds(
        IReadOnlyDictionary<Guid, DirectoryTreeNode> tree, Guid id)
    {
        var children = ChildrenOf(tree);
        var result = new HashSet<Guid>();
        var stack = new Stack<Guid>();
        if (tree.ContainsKey(id))
        {
            stack.Push(id);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!result.Add(current))
            {
                continue;
            }

            if (children.TryGetValue(current, out var childIds))
            {
                foreach (var childId in childIds)
                {
                    stack.Push(childId);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Height of the subtree rooted at <paramref name="id"/> in the
    /// normalized tree (a leaf is 1); 0 when the id is not in the tree.
    /// Moving a directory under a parent at depth d is legal only
    /// when d + height &lt;= <see cref="MaxDepth"/>.
    /// </summary>
    public static int SubtreeHeight(
        IReadOnlyDictionary<Guid, DirectoryTreeNode> tree, Guid id)
    {
        if (!tree.TryGetValue(id, out var node))
        {
            return 0;
        }

        var height = 1;
        foreach (var descendantId in SubtreeIds(tree, id))
        {
            height = Math.Max(height, tree[descendantId].Depth - node.Depth + 1);
        }

        return height;
    }

    private static void BreakCycles(Dictionary<Guid, Guid?> parent)
    {
        // Functional graph (each node has at most one parent): walk
        // every chain once. Meeting a node already on the current
        // walk means the walk's tail is a cycle; break it at the
        // cycle's smallest GUID (string ordinal) so the choice does
        // not depend on iteration or arrival order.
        var done = new HashSet<Guid>();
        foreach (var start in parent.Keys
                     .OrderBy(id => id.ToString("D"), StringComparer.Ordinal))
        {
            if (done.Contains(start))
            {
                continue;
            }

            var path = new List<Guid>();
            var indexInPath = new Dictionary<Guid, int>();
            Guid? current = start;
            while (current is { } nodeId
                   && !done.Contains(nodeId)
                   && !indexInPath.ContainsKey(nodeId))
            {
                indexInPath[nodeId] = path.Count;
                path.Add(nodeId);
                current = parent[nodeId];
            }

            if (current is { } cycleEntry
                && indexInPath.TryGetValue(cycleEntry, out var cycleStart))
            {
                var breakNode = path.Skip(cycleStart)
                    .MinBy(id => id.ToString("D"), StringComparer.Ordinal);
                parent[breakNode] = null;
            }

            foreach (var nodeId in path)
            {
                done.Add(nodeId);
            }
        }
    }

    private static void PromoteOverDeep(Dictionary<Guid, Guid?> parent)
    {
        // Depths in the orphan/cycle-normalized tree; every node
        // deeper than MaxDepth reads as top level. Computed from
        // the pre-promotion depths in one pass, so the result is a
        // pure function of the parent map.
        var depth = new Dictionary<Guid, int>(parent.Count);
        int DepthOf(Guid id)
        {
            if (depth.TryGetValue(id, out var cached))
            {
                return cached;
            }

            // Iterative with an explicit stack: a hostile merged
            // chain could be arbitrarily long before promotion.
            var chain = new List<Guid>();
            var current = id;
            while (!depth.ContainsKey(current) && parent[current] is { } parentId)
            {
                chain.Add(current);
                current = parentId;
            }

            var currentDepth = depth.TryGetValue(current, out var known) ? known : 1;
            depth[current] = currentDepth;
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                depth[chain[i]] = ++currentDepth;
            }

            return depth[id];
        }

        foreach (var id in parent.Keys.ToList())
        {
            if (DepthOf(id) > MaxDepth)
            {
                parent[id] = null;
            }
        }
    }
}
