namespace SpecCompiler;

/// <summary>A rule condition reads an attribute that 'Given' does not set. The message is its path.</summary>
internal sealed class MissingInputException(string path) : Exception(path);

/// <summary>Runs the rules on the concrete values of one acceptance item.</summary>
internal sealed class AcceptanceRun
{
    private string? _actor;

    /// <summary>Attribute path to its current value.</summary>
    public Map State { get; } = [];

    public SortedSet<string> Notified { get; } = new(CodePointComparer.Instance);

    public bool Fired { get; private set; }

    public AcceptanceRun(Map acceptance)
    {
        foreach (var g in acceptance.Maps("given")) State[g.Str("path")] = g["value"];
    }

    /// <summary>Apply the effects of the first row whose condition holds.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="gap">The rule is known to leave cases open.</param>
    /// <param name="overlap">The rule is known to have two results for one case.</param>
    /// <returns>False if the rule gives no single answer for these values. Then nothing is applied.</returns>
    public bool Fire(Map rule, bool gap, bool overlap)
    {
        _actor = rule.Obj("trigger").Get("actor") as string;
        // Every row is evaluated, so an input that only a later row reads must be given as well.
        var hits = rule.Maps("rows").Where(row => Holds(row.Obj("when"), strict: true)).ToList();
        if (hits.Count == 0) return !gap;
        var hit = hits[0];
        if (overlap && hits.Any(h => !Value.Same(h["then"], hit["then"]))) return false;
        Fired = true;
        foreach (var e in hit.Maps("then"))
        {
            if (e.ContainsKey("set")) State[e.Str("set")] = Operand(e["value"], strict: true);
            else if (e.ContainsKey("notify")) Notified.Add(e.Str("notify"));
            else if (e.ContainsKey("by"))
            {
                bool up = e.ContainsKey("increase");
                string path = e.Str(up ? "increase" : "decrease");
                State[path] = Value.Add(Read(path, strict: true), Operand(e["by"], strict: true), subtract: !up);
            }
        }
        return true;
    }

    /// <summary>
    /// Evaluate a predicate. Strict (rule conditions): a missing input is an error.
    /// Otherwise (expected results) it means "not set".
    /// </summary>
    public bool Holds(Map p, bool strict)
    {
        if (p.ContainsKey("always")) return true;
        if (p.ContainsKey("all")) return p.Maps("all").All(x => Holds(x, strict));
        if (p.ContainsKey("any")) return p.Maps("any").Any(x => Holds(x, strict));
        if (p.ContainsKey("not")) return !Holds(p.Obj("not"), strict);
        if (p.ContainsKey("actorIs")) return _actor == p.Str("actorIs");
        if (p.ContainsKey("notified")) return Notified.Contains(p.Str("notified"));

        string op = p.Str("op");
        object? left = Read(p.Str("left"), strict);
        if (op == "exists") return left is not null || strict;
        if (op == "in") return p.List("right").Any(v => Value.Same(left, v));
        object? right = Operand(p["right"], strict);
        if (left is null || right is null) return op == "!=" && !Value.Same(left, right);
        return op switch
        {
            "==" => Value.Same(left, right),
            "!=" => !Value.Same(left, right),
            "<" => Value.Compare(left, right) < 0,
            "<=" => Value.Compare(left, right) <= 0,
            ">" => Value.Compare(left, right) > 0,
            ">=" => Value.Compare(left, right) >= 0,
            _ => throw new InvalidOperationException($"operator {op}"),
        };
    }

    private object? Operand(object? v, bool strict) => IrIndex.RefOf(v) is { } path ? Read(path, strict) : v;

    private object? Read(string path, bool strict) =>
        State.TryGetValue(path, out var v) ? v : strict ? throw new MissingInputException(path) : null;
}
