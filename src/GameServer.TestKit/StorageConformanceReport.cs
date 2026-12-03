using System.Text;

namespace GameServer.TestKit;

/// <summary>What the compact storage check found wrong (slice 019 FR-032).</summary>
public enum StorageConformanceProblem
{
    /// <summary>
    /// Set to its type's default, the member is left out of the compact document and reads back as another value (a member
    /// initializer or a constructor default other than the type's default).
    /// </summary>
    DefaultNotPreserved,

    /// <summary>The member is <c>required</c>: left out when it holds its default, reading the document back throws.</summary>
    RequiredMember,

    /// <summary>The sample state with every member set does not read back the same through the compact format.</summary>
    SampleNotPreserved,

    /// <summary>The kit cannot build the sample state (a member type without a sample value): pass a sample state.</summary>
    SampleNotSerializable,
}

/// <summary>One finding: the problem, the member path (C# names joined by '.'; empty for the whole state) and the fix.</summary>
public sealed record StorageConformanceFinding(StorageConformanceProblem Problem, string Path, string Message)
{
    /// <summary><c>{problem}: {path} — {message}</c>.</summary>
    public override string ToString() => Path.Length == 0 ? $"{Problem} — {Message}" : $"{Problem}: {Path} — {Message}";
}

/// <summary>Result of <see cref="StorageConformance"/> for one state type; passed when there is no finding.</summary>
public sealed class StorageConformanceReport
{
    internal StorageConformanceReport(Type stateType, IReadOnlyList<StorageConformanceFinding> findings)
    {
        StateType = stateType;
        Findings = findings;
    }

    public Type StateType { get; }

    public IReadOnlyList<StorageConformanceFinding> Findings { get; }

    public bool Passed => Findings.Count == 0;

    /// <summary>Throws <see cref="StorageConformanceException"/> with one line per finding when not passed.</summary>
    public void ThrowIfFailed()
    {
        if (!Passed)
        {
            throw new StorageConformanceException(this);
        }
    }

    public override string ToString()
    {
        var text = new StringBuilder();
        text.Append(Passed ? "Compact storage conformance passed" : $"Compact storage conformance failed with {Findings.Count} finding(s)")
            .Append(" for ").Append(StateType.Name).Append('.');
        foreach (var finding in Findings)
        {
            text.Append('\n').Append(finding);
        }

        return text.ToString();
    }
}

/// <summary>Thrown by <see cref="StorageConformanceReport.ThrowIfFailed"/>; the message lists every finding.</summary>
public sealed class StorageConformanceException : Exception
{
    public StorageConformanceException(StorageConformanceReport report)
        : base((report ?? throw new ArgumentNullException(nameof(report))).ToString())
    {
        Report = report;
    }

    public StorageConformanceReport Report { get; }
}
