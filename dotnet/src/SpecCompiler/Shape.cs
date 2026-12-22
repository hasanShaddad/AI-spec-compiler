namespace SpecCompiler;

/// <summary>
/// What each file must look like before anything can be read from it. The same tables as in the reference (source.py).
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
            ("name!", Value), ("type!", Value), ("ar", List), ("values", List), ("values_ar", Lists))))))),
        ("flows", new Units(new(("id!", Value), ("entity!", Value), ("state!", Value), ("states!", List), ("initial!", Value), ("terminal!", List),
            ("events", new Named(new(("ar", List)))), ("transitions!", new Units(new(("from!", Value), ("to!", Value), ("event!", Value))))))),
        ("terms", new Units(new(("id!", Value), ("name!", Value), ("definition!", Value), ("ar", List)))),
        ("constants", new Named(new(("ar", List)))));

    public static readonly Shape Story = new Keys(
        ("covers", List), ("uses", List), ("requires", List), ("rules", Lists), ("ensures", List), ("acceptance", List), ("non_goals", List));

    public static readonly Shape Brd = new Keys(
        ("id!", Value), ("sections", new Units(new Keys(("id!", Value)))), ("requirements", new Units(new Keys(("id!", Value)))), ("out_of_scope", List));

    /// <summary>One entry for each required key that is missing and each value of the wrong kind.</summary>
    public List<(string Place, string Message)> Check(Map raw, string place)
    {
        var problems = new List<(string, string)>();
        Visit(raw, this, "", place);
        return problems;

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
                    foreach (var (k, sub) in keys.Of)
                    {
                        bool required = k.EndsWith('!');
                        string key = k.TrimEnd('!');
                        if (required && !map.ContainsKey(key)) problems.Add((path, $"missing key '{key}'"));
                        else if (required || SpecCompiler.Value.Truthy(map.Get(key))) Visit(map[key], sub, key, $"{path}{(path == place ? '#' : '/')}{key}");
                    }
                    break;
            }
        }
    }
}
