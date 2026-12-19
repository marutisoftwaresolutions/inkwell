namespace Blog.Core.Services;

/// <summary>A named piece of the schema upgrade that runs, succeeds or fails on its own.</summary>
public sealed record MigrationStep(string Name, string Sql);

/// <summary>
/// Splits the startup schema upgrade into its separate statements. The upgrade used to run as one batch of
/// more than eighty statements: the first one to fail (a timeout on a large table, a missing permission)
/// abandoned every statement after it, on every start, and the only trace was one line in a log the
/// operator rarely sees. Run step by step, one failure costs one step, and each failure can be named.
///
/// The batch is a sequence of top-level <c>IF</c> statements written at one indentation; a step starts at
/// each <c>IF</c> on that outermost indentation and carries the comment lines just above it, which give it
/// its name. Text before the first <c>IF</c> that is not a comment would be lost, so it is refused. Pure.
/// </summary>
public static class MigrationSteps
{
    public static IReadOnlyList<MigrationStep> Split(string batch)
    {
        var lines = (batch ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        var margin = lines.Where(l => l.Trim().Length > 0).Select(Indent).DefaultIfEmpty(0).Min();

        var steps = new List<MigrationStep>();
        var current = new List<string>();
        var pendingComments = new List<string>();
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            var outermost = trimmed.Length > 0 && Indent(line) == margin;
            if (outermost && trimmed.StartsWith("--", StringComparison.Ordinal) && current.Count > 0 && !IsOpen(current))
            {
                // A comment between two statements belongs to the one below it.
                Flush(steps, current);
                pendingComments.Add(line);
                continue;
            }
            if (outermost && trimmed.StartsWith("IF ", StringComparison.OrdinalIgnoreCase))
            {
                if (current.Count > 0 && !IsOpen(current)) Flush(steps, current);
                if (current.Count == 0) { current.AddRange(pendingComments); pendingComments.Clear(); }
            }
            if (current.Count == 0 && trimmed.Length > 0 && !trimmed.StartsWith("--", StringComparison.Ordinal) && !trimmed.StartsWith("IF ", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The schema upgrade has a statement that is not an IF block at the outer level: " + trimmed);
            if (current.Count == 0 && trimmed.StartsWith("--", StringComparison.Ordinal)) { pendingComments.Add(line); continue; }
            if (current.Count > 0 || trimmed.Length > 0) current.Add(line);
        }
        Flush(steps, current);
        return steps;
    }

    private static int Indent(string line) => line.Length - line.TrimStart().Length;

    /// <summary>A BEGIN without its END yet: the statement continues on the next lines.</summary>
    private static bool IsOpen(List<string> lines)
    {
        var depth = 0;
        foreach (var line in lines)
        {
            var code = line.Split("--", 2)[0];
            foreach (var word in System.Text.RegularExpressions.Regex.Matches(code, @"\b(BEGIN|END)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                depth += string.Equals(((System.Text.RegularExpressions.Match)word).Value, "BEGIN", StringComparison.OrdinalIgnoreCase) ? 1 : -1;
        }
        return depth > 0;
    }

    private static void Flush(List<MigrationStep> steps, List<string> lines)
    {
        var body = string.Join("\n", lines).Trim('\n');
        lines.Clear();
        if (body.Trim().Length == 0) return;
        steps.Add(new MigrationStep(NameOf(body), body));
    }

    private static string NameOf(string body)
    {
        var first = body.Split('\n').Select(l => l.Trim()).First(l => l.Length > 0);
        var name = first.StartsWith("--", StringComparison.Ordinal) ? first.TrimStart('-', ' ') : first;
        return name.Length > 120 ? name[..117] + "..." : name;
    }
}
