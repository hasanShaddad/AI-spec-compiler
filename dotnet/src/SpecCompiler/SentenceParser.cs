namespace SpecCompiler;

/// <summary>A sentence could not be compiled. Code is the diagnostic it becomes.</summary>
internal abstract class SentenceException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The grammar does not cover the sentence: it is free text and becomes a blocking open question.</summary>
internal sealed class ParseException(string message) : SentenceException("E-FREE-TEXT", message);

/// <summary>The sentence is well-formed but refers to an unknown or ambiguous name.</summary>
internal sealed class ResolveException(string code, string message) : SentenceException(code, message);

/// <summary>
/// Deterministic sentence parser (compiler-logic.md, section 7). One grammar over
/// canonical tokens serves English, Arabic and mixed sentences.
/// </summary>
internal sealed class SentenceParser(Model model, IEnumerable<string> entities)
{
    private static readonly Dictionary<string, string> Comparisons = new()
    {
        ["EQ"] = "==", ["NE"] = "!=", ["GT"] = ">", ["GE"] = ">=", ["LT"] = "<", ["LE"] = "<=",
    };

    private static readonly Token EndToken = new(TokenKind.End, null);

    private List<string> _scope = [.. entities];   // entity names; the first is the primary entity
    private List<Token> _tokens = [];
    private int _pos;

    // ---- token helpers -------------------------------------------------
    private void Load(object? text)
    {
        _tokens = Lexicon.Lex(model.ApplyAliases(Normalizer.Normalize(text)));
        _pos = 0;
    }

    private Token Peek(int k = 0) => _pos + k < _tokens.Count ? _tokens[_pos + k] : EndToken;

    private bool At(TokenKind kind, string? value = null, int k = 0)
    {
        var t = Peek(k);
        return t.Kind == kind && (value is null || t.Value as string == value);
    }

    private bool AtKeyword(string value, int k = 0) => At(TokenKind.Keyword, value, k);

    private object? Take(TokenKind kind, string? value, string what)
    {
        var t = Peek();
        if (!At(kind, value))
            throw new ParseException($"expected {what}, found {(t.Value is null ? "end of sentence" : PyText.Str(t.Value))}");
        _pos++;
        return t.Value;
    }

    private string TakeName(string what) => (string)Take(TokenKind.Name, null, what)!;

    private void TakeKeyword(string value, string what) => Take(TokenKind.Keyword, value, what);

    private bool Opt(TokenKind kind, string value)
    {
        if (!At(kind, value)) return false;
        _pos++;
        return true;
    }

    private bool OptKeyword(string value) => Opt(TokenKind.Keyword, value);

    private void OptComma() => Opt(TokenKind.Punctuation, "COMMA");

    private void End()
    {
        Opt(TokenKind.Punctuation, "DOT");
        if (!At(TokenKind.End)) throw new ParseException($"unexpected '{PyText.Str(Peek().Value)}' after the end of the sentence");
    }

    // ---- names ---------------------------------------------------------
    private string Actor()
    {
        string n = TakeName("an actor name");
        return model.Actors.ContainsKey(n) ? n : throw new ResolveException("E-REF", $"unknown actor '{n}'");
    }

    private string Entity()
    {
        string n = TakeName("an entity name");
        return model.Entities.ContainsKey(n) ? n : throw new ResolveException("E-REF", $"unknown entity '{n}'");
    }

    private string Event()
    {
        string n = TakeName("an event verb");
        if (model.Events.ContainsKey(n)) return n;
        if (n.EndsWith('s') && model.Events.ContainsKey(n[..^1])) return n[..^1];
        if (n.EndsWith("es", StringComparison.Ordinal) && model.Events.ContainsKey(n[..^2])) return n[..^2];
        throw new ResolveException("E-REF", $"unknown event '{n}'");
    }

    private string? TryPath(string name)
    {
        if (name.Contains('.')) return model.Attribute(name) is null ? null : name;
        if (_scope.Count == 0) return null;
        if (model.Attribute($"{_scope[0]}.{name}") is not null) return $"{_scope[0]}.{name}";
        var hits = _scope.Skip(1).Where(e => model.Attribute($"{e}.{name}") is not null).ToList();
        if (hits.Count > 1)
            throw new ResolveException("E-AMBIG-ATTR", $"'{name}' exists on {string.Join(", ", hits)}; qualify it");
        return hits.Count == 1 ? $"{hits[0]}.{name}" : null;
    }

    private string Path()
    {
        string n = TakeName("an attribute");
        return TryPath(n) ?? throw new ResolveException("E-REF", $"unknown attribute '{n}'");
    }

    private object? Literal()
    {
        if (At(TokenKind.Number)) return Take(TokenKind.Number, null, "a number");
        string n = TakeName("a value");
        return n.ToLowerInvariant() switch { "true" => true, "false" => false, _ => n };
    }

    private object? Operand()
    {
        if (At(TokenKind.Name) && TryPath((string)Peek().Value!) is { } p)
        {
            _pos++;
            return new Map { ["ref"] = p };
        }
        return Literal();
    }

    // ---- predicates ----------------------------------------------------
    private Map Clause()
    {
        if (OptKeyword("ACTOR_IS")) return new Map { ["actorIs"] = model.ActorId(Actor()) };
        if (OptKeyword("NOTIFIED")) return new Map { ["notified"] = model.ActorId(Actor()) };   // Arabic order: verb first
        if (At(TokenKind.Name) && AtKeyword("NOTIFIED", 1))                                     // English order
        {
            string a = Actor();
            _pos++;
            return new Map { ["notified"] = model.ActorId(a) };
        }
        // Check the shape before resolving names, so that free text is reported as free text.
        var next = Peek(1);
        if (!At(TokenKind.Name) || next.Kind != TokenKind.Keyword || (next.Value as string != "IN" && !Comparisons.ContainsKey((string)next.Value!)))
            throw new ParseException("expected '<attribute> <comparison> <value>'");
        string left = Path();
        if (OptKeyword("IN"))
        {
            var values = new List<object?> { Literal() };
            while (At(TokenKind.Punctuation, "COMMA") && Peek(1).Kind is TokenKind.Name or TokenKind.Number)
            {
                _pos++;
                values.Add(Literal());
            }
            return new Map { ["left"] = left, ["op"] = "in", ["right"] = values };
        }
        string op = Comparisons[(string)Take(TokenKind.Keyword, null, "a comparison")!];
        return new Map { ["left"] = left, ["op"] = op, ["right"] = Operand() };
    }

    private Map Predicate()
    {
        var ors = new List<object?>();
        do
        {
            var ands = new List<object?> { Clause() };
            while (OptKeyword("AND")) ands.Add(Clause());
            ors.Add(ands.Count == 1 ? ands[0] : new Map { ["all"] = ands });
        } while (OptKeyword("OR"));
        return ors.Count == 1 ? (Map)ors[0]! : new Map { ["any"] = ors };
    }

    // ---- sentences -----------------------------------------------------
    private Map Trigger()
    {
        string actor = Actor(), ev = Event(), entity = Entity();
        if (!model.Events[ev].Contains(entity))
            throw new ResolveException("E-REF", $"event '{ev}' is not declared for {entity}");
        return new Map { ["actor"] = actor, ["event"] = ev, ["entity"] = entity };
    }

    private Map Action()
    {
        if (OptKeyword("SET"))
        {
            string p = Path();
            TakeKeyword("TO", "'to'");
            return new Map { ["set"] = p, ["value"] = Operand() };
        }
        if (OptKeyword("NOTIFY")) return new Map { ["notify"] = model.ActorId(Actor()) };
        if (OptKeyword("CREATE")) return new Map { ["create"] = model.EntityId(Entity()) };
        foreach (var (keyword, kind) in (ReadOnlySpan<(string, string)>)[("INCREASE", "increase"), ("DECREASE", "decrease")])
            if (OptKeyword(keyword))
            {
                string p = Path();
                TakeKeyword("BY", "'by'");
                return new Map { [kind] = p, ["by"] = Operand() };
            }
        if (OptKeyword("DEDUCT"))                     // deduct X from Y
        {
            object? v = Operand();
            TakeKeyword("FROM", "'from'");
            return new Map { ["decrease"] = Path(), ["by"] = v };
        }
        if (OptKeyword("ADD"))                        // add X to Y
        {
            object? v = Operand();
            TakeKeyword("TO", "'to'");
            return new Map { ["increase"] = Path(), ["by"] = v };
        }
        throw new ParseException("expected an action: set, notify, create, increase, decrease, deduct or add");
    }

    /// <summary>A rule sentence: {trigger (or null), when, then}.</summary>
    public Map Rule(object? text)
    {
        Load(text);
        Map? trigger = null;
        var when = new Map { ["always"] = true };
        if (OptKeyword("WHEN"))
        {
            trigger = Trigger();
            string entity = trigger.Str("entity");
            if (_scope.Contains(entity))              // the trigger's entity becomes primary
                _scope = [entity, .. _scope.Where(e => e != entity)];
            OptComma();
        }
        if (OptKeyword("IF"))
        {
            when = Predicate();
            OptComma();
        }
        OptKeyword("THEN");
        TakeKeyword("SHALL", "'the system shall'");
        var effects = new List<object?> { Action() };
        while (OptKeyword("AND")) effects.Add(Action());
        End();
        return new Map { ["trigger"] = trigger, ["when"] = when, ["then"] = effects };
    }

    /// <summary>A bare condition, used by requires, ensures and transition guards.</summary>
    public Map Condition(object? text)
    {
        Load(text);
        var p = Predicate();
        End();
        return p;
    }

    /// <summary>An acceptance sentence: {given, when, then}.</summary>
    public Map Acceptance(object? text)
    {
        Load(text);
        TakeKeyword("GIVEN", "'Given'");
        var given = new List<object?>();
        do
        {
            string p = Path();
            TakeKeyword("EQ", "'is'");
            given.Add(new Map { ["path"] = p, ["value"] = Literal() });
        } while (OptKeyword("AND"));
        OptComma();
        TakeKeyword("WHEN", "'When'");
        var trigger = Trigger();
        OptComma();
        TakeKeyword("THEN", "'Then'");
        var then = Predicate();
        End();
        return new Map
        {
            ["given"] = given,
            ["when"] = $"{trigger.Str("entity")}.{trigger.Str("event")}",
            ["then"] = then.Get("all") ?? new List<object?> { then },
        };
    }
}
