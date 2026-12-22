namespace SpecCompiler;

/// <summary>
/// What each file must look like before anything can be read from it. The same tables as in the reference (source.py).
/// Every key the compiler or the specification knows is here (compiler-logic.md, section 1.2). Any other is reported.
/// </summary>
internal abstract record Shape
{
    private sealed record Any : Shape;
    private sealed record ListOfAny : Shape;
    private sealed record ListsByName : Shape;                       // name to list
    private sealed record Units(Keys Item) : Shape;                  // a list of mappings
    private sealed record Named(Keys Item) : Shape;                  // name to a mapping, which may be empty
    private sealed record Keys(params (string Key, Shape Kind)[] Of) : Shape;   // "!" marks a required key

    private static readonly Shape Value = new Any(), List = new ListOfAny(), Lists = new ListsByName();

    public static readonly Shape Model = new Keys(
        ("project!", new Keys(("id!", Value), ("name!", Value))),
        ("actors", new Units(new(("id!", Value), ("name!", Value), ("ar", List), ("can", List)))),
        ("entities", new Units(new(("id!", Value), ("name!", Value), ("ar", List), ("attributes!", new Units(new(
            ("name!", Value), ("type!", Value), ("required", Value), ("min", Value), ("max", Value), ("pattern", Value), ("values", List),
            ("target", Value), ("ar", List), ("values_ar", Lists))))))),
        ("flows", new Units(new(("id!", Value), ("entity!", Value), ("state!", Value), ("states!", List), ("initial!", Value), ("terminal!", List),
            ("events", new Named(new(("ar", List)))), ("transitions!", new Units(new(
                ("from!", Value), ("to!", Value), ("event!", Value), ("actor", Value), ("if", Value))))))),
        ("terms", new Units(new(("id!", Value), ("name!", Value), ("definition!", Value), ("ar", List)))),
        ("constants", new Named(new(("ar", List)))));

    public static readonly Shape Story = new Keys(
        ("id", Value), ("title", Value), ("actor", Value), ("goal", Value),   // reported elsewhere when missing
        ("covers", List), ("uses", List), ("requires", List), ("rules", Lists), ("ensures", List), ("acceptance", List), ("non_goals", List));

    public static readonly Shape Brd = new Keys(
        ("id!", Value), ("title", Value), ("version", Value),
        ("sections", new Units(new(("id!", Value), ("title", Value), ("text", Value)))),
        ("requirements", new Units(new(("id!", Value), ("type", Value), ("text", Value), ("section", Value), ("priority", Value), ("status", Value),
            ("measure", Value)))),                                             // its keys are checked by the schema
        ("out_of_scope", List));

    /// <summary>Problems: required keys that are missing and values of the wrong kind. Unknown: keys that are not in the tables.</summary>
    public (List<(string Place, string Message)> Problems, List<(string Place, string Message)> Unknown) Check(Map raw, string place)
    {
        List<(string, string)> problems = [], unknown = [];
        Visit(raw, this, "", place);
        return (problems, unknown);

        T? Expect<T>(object? value, string what, string name, string path) where T : class
        {
            if (value is not T) problems.Add((path, $"'{name}' must be a {what}"));
            return value as T;
        }

        void Visit(object? value, Shape kind, string name, string path)
        {
            switch (kind)
            {
                case ListOfAny: Expect<List<object?>>(value, "list", name, path); break;
                case ListsByName:
                    foreach (var (k, v) in Expect<Map>(value, "mapping", name, path) ?? []) Visit(v, List, k, $"{path}/{k}");
                    break;
                case Units u:
                    foreach (var (i, v) in (Expect<List<object?>>(value, "list", name, path) ?? []).Index()) Visit(v, u.Item, name, $"{path}[{i}]");
                    break;
                case Named n:
                    foreach (var (k, v) in Expect<Map>(value, "mapping", name, path) ?? [])
                        if (SpecCompiler.Value.Truthy(v)) Visit(v, n.Item, k, $"{path}/{k}");
                    break;
                case Keys keys when Expect<Map>(value, "mapping", name, path) is { } map:
                    char separator = path == place ? '#' : '/';
                    string[] known = [.. keys.Of.Select(k => k.Key.TrimEnd('!'))];
                    unknown.AddRange(map.Keys.Where(k => !known.Contains(k)).Select(k =>
                        ($"{path}{separator}{k}", $"unknown key '{k}': its content is not read. Known keys here: {string.Join(", ", known)}")));
                    foreach (var (k, sub) in keys.Of)
                    {
                        bool required = k.EndsWith('!');
                        string key = k.TrimEnd('!');
                        if (required && !map.ContainsKey(key)) problems.Add((path, $"missing key '{key}'"));
                        else if (required || SpecCompiler.Value.Truthy(map.Get(key))) Visit(map[key], sub, key, $"{path}{separator}{key}");
                    }
                    break;
            }
        }
    }
}
