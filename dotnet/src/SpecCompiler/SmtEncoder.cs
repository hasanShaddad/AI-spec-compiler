using System.Numerics;
using Microsoft.Z3;

namespace SpecCompiler;

/// <summary>The state after a rule row fires: changed attributes, and who was notified.</summary>
internal sealed record SymbolicState(OrderedDictionary<string, Expr> Values, Dictionary<string, BoolExpr> Notified);

/// <summary>Predicates to Z3. Strings and enum values are interned as integers.</summary>
internal sealed class SmtEncoder(IrIndex ix, Context ctx)
{
    private const uint TimeoutMs = 5000;
    private readonly Dictionary<string, int> _codes = [];
    private readonly SortedDictionary<string, Expr> _vars = new(CodePointComparer.Instance);

    public IntExpr ActorVar { get; } = ctx.MkIntConst("$actor");

    public IntExpr Code(string s)
    {
        if (!_codes.TryGetValue(s, out int n)) _codes[s] = n = _codes.Count + 1;
        return ctx.MkInt(n);
    }

    private Expr Var(string path)
    {
        if (!_vars.TryGetValue(path, out var v))
            _vars[path] = v = ix.TypeOf(path) switch
            {
                "decimal" => ctx.MkRealConst(path),
                "bool" => ctx.MkBoolConst(path),
                _ => ctx.MkIntConst(path),
            };
        return v;
    }

    private Expr Const(string path, object? v) => ix.TypeOf(path) switch
    {
        "bool" => ctx.MkBool(Value.Truthy(v)),
        "int" or "decimal" => Number(v),
        _ => Code(PyText.Str(v)),
    };

    /// <summary>An exact numeral. 2.5 stays 2.5 even when it meets an int attribute.</summary>
    private ArithExpr Number(object? v)
    {
        if (v is BigInteger i) return ctx.MkInt(PyText.Str(i));
        var (negative, digits, point) = PyText.Digits((double)v!);
        var n = BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
        if (negative) n = -n;
        int scale = digits.Length - point;   // value = n / 10^scale
        if (scale <= 0) return ctx.MkInt(PyText.Str(n * BigInteger.Pow(10, -scale)));
        return ctx.MkReal($"{PyText.Str(n)}/{PyText.Str(BigInteger.Pow(10, scale))}");
    }

    /// <summary>Declared bounds and enum values of the attributes.</summary>
    public List<BoolExpr> Domain(IEnumerable<string> paths)
    {
        var cs = new List<BoolExpr>();
        foreach (string p in paths.Distinct().Order(CodePointComparer.Instance))
        {
            var v = Var(p);
            if (ix.Attribute(p) is not { } a) continue;
            if (IrIndex.IsNumeric(a.Str("type")))
            {
                if (a.ContainsKey("min")) cs.Add(Compare(">=", v, Number(a["min"])));
                if (a.ContainsKey("max")) cs.Add(Compare("<=", v, Number(a["max"])));
            }
            else if (a.Str("type") == "enum")
                cs.Add(ctx.MkOr([.. a.Strings("values").Select(x => ctx.MkEq(v, Code(x)))]));
        }
        return cs;
    }

    private Expr Term(SymbolicState? after, string path) =>
        after is not null && after.Values.TryGetValue(path, out var e) ? e : Var(path);

    private Expr Operand(SymbolicState? after, string path, object? v) =>
        IrIndex.RefOf(v) is { } r ? Term(after, r) : Const(path, v);

    /// <summary>Encode a predicate, over the original state or over the state after a row fired.</summary>
    public BoolExpr Predicate(Map p, SymbolicState? after = null)
    {
        if (p.ContainsKey("always")) return ctx.MkTrue();
        if (p.ContainsKey("all")) return And(p.Maps("all").Select(x => Predicate(x, after)));
        if (p.ContainsKey("any")) return Or(p.Maps("any").Select(x => Predicate(x, after)));
        if (p.ContainsKey("not")) return ctx.MkNot(Predicate(p.Obj("not"), after));
        if (p.ContainsKey("actorIs")) return ctx.MkEq(ActorVar, Code(p.Str("actorIs")));
        if (p.ContainsKey("notified"))
        {
            string who = p.Str("notified");
            return after is not null && after.Notified.TryGetValue(who, out var told) ? told : ctx.MkBoolConst($"$notified:{who}");
        }
        string path = p.Str("left"), op = p.Str("op");
        if (op == "exists") return ctx.MkTrue();
        var left = Term(after, path);
        return op == "in"
            ? Or(p.List("right").Select(v => Compare("==", left, Const(path, v))))
            : Compare(op, left, Operand(after, path, p["right"]));
    }

    public BoolExpr And(IEnumerable<BoolExpr> xs) => ctx.MkAnd([.. xs]);

    public BoolExpr Or(IEnumerable<BoolExpr> xs) => ctx.MkOr([.. xs]);

    public BoolExpr Not(BoolExpr x) => ctx.MkNot(x);

    private BoolExpr Compare(string op, Expr left, Expr right)
    {
        if (op is "==" or "!=")
        {
            if (left is ArithExpr la && right is ArithExpr ra) (left, right) = Align(la, ra);
            var eq = ctx.MkEq(left, right);
            return op == "==" ? eq : ctx.MkNot(eq);
        }
        var (a, b) = Align((ArithExpr)left, (ArithExpr)right);
        return op switch
        {
            "<" => ctx.MkLt(a, b),
            "<=" => ctx.MkLe(a, b),
            ">" => ctx.MkGt(a, b),
            ">=" => ctx.MkGe(a, b),
            _ => throw new InvalidOperationException($"operator {op}"),
        };
    }

    /// <summary>When an int meets a real, compare both as reals.</summary>
    private (ArithExpr, ArithExpr) Align(ArithExpr a, ArithExpr b) =>
        a.IsInt == b.IsInt ? (a, b) : (a.IsInt ? ctx.MkInt2Real((IntExpr)a) : a, b.IsInt ? ctx.MkInt2Real((IntExpr)b) : b);

    /// <summary>Run the effects of a row in order.</summary>
    public SymbolicState Apply(IEnumerable<Map> effects)
    {
        var state = new SymbolicState([], ix.Actor.Keys.ToDictionary(a => a, _ => ctx.MkFalse()));
        foreach (var e in effects)
        {
            if (e.ContainsKey("set")) state.Values[e.Str("set")] = Operand(state, e.Str("set"), e["value"]);
            else if (e.ContainsKey("notify")) state.Notified[e.Str("notify")] = ctx.MkTrue();
            else if (e.ContainsKey("by"))
            {
                bool up = e.ContainsKey("increase");
                string path = e.Str(up ? "increase" : "decrease");
                var (cur, amount) = Align((ArithExpr)Term(state, path), (ArithExpr)Operand(state, path, e["by"]));
                state.Values[path] = up ? ctx.MkAdd(cur, amount) : ctx.MkSub(cur, amount);
            }
        }
        return state;
    }

    /// <summary>Ways in which a changed number can leave the bounds of its attribute.</summary>
    public List<BoolExpr> Violations(string path, Expr value)
    {
        var v = new List<BoolExpr>();
        if (ix.Attribute(path) is not { } a || !IrIndex.IsNumeric(a.Str("type"))) return v;
        if (a.ContainsKey("min")) v.Add(Compare("<", value, Number(a["min"])));
        if (a.ContainsKey("max")) v.Add(Compare(">", value, Number(a["max"])));
        return v;
    }

    /// <summary>Ask the solver. The example is a concrete case when the answer is yes.</summary>
    public (Status Status, Map? Example) Solve(IEnumerable<BoolExpr> constraints)
    {
        using var solver = ctx.MkSolver();
        solver.Set("timeout", TimeoutMs);
        solver.Add(constraints);
        var status = solver.Check();
        return (status, status == Status.SATISFIABLE ? Example(solver.Model) : null);
    }

    private Map Example(Microsoft.Z3.Model model)
    {
        var example = new Map();
        foreach (var (path, v) in _vars)
            example[path] = model.Eval(v, completion: true) switch
            {
                BoolExpr b => b.IsTrue,
                RatNum r => (double)r.BigIntNumerator / (double)r.BigIntDenominator,
                IntNum n when ix.TypeOf(path) == "int" => n.BigInteger,
                IntNum n => Decode(n.BigInteger),
                var other => other.ToString(),
            };
        return example;
    }

    /// <summary>The text behind a code. A number with no text stands for any other value.</summary>
    private object Decode(BigInteger n)
    {
        foreach (var (text, code) in _codes)
            if (code == n) return text;
        return n;
    }
}
