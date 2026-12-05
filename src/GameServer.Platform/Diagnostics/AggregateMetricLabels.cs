namespace GameServer.Platform.Diagnostics;

/// <summary>Label values of the slice 026 aggregate counters (FR-045); never a player or request id (OBS rule).</summary>
public static class AggregateMetricLabels
{
    /// <summary><c>writer</c>: a command changed the document.</summary>
    public const string Command = "command";

    /// <summary><c>writer</c>: a command wrote the document unchanged (FR-040).</summary>
    public const string WriteBack = "write_back";

    /// <summary><c>writer</c>: a single-aggregate writer (login, session epoch, purge).</summary>
    public const string Writer = "writer";

    /// <summary><c>writer</c>: the bulk upgrade host mode.</summary>
    public const string Bulk = "bulk";

    /// <summary><c>kind</c>: a split target built from its source was stored for the first time.</summary>
    public const string Materialized = "materialized";

    /// <summary><c>kind</c>: a source document carries a split target's entry.</summary>
    public const string Carried = "carried";

    /// <summary><c>kind</c>: a source document dropped a split target's entry.</summary>
    public const string Pruned = "pruned";
}
