"""Reading the YAML sources. Errors name the file and the line."""
import yaml

# Limits for text that may come from outside. Aliases count as if they were written out: without that, a small
# file could grow without end in memory, or refer to itself.
MAX_CHARS = 1_000_000
MAX_NODES = 200_000
MAX_DEPTH = 100


class SourceError(Exception):
    """A source file cannot be read as written."""


class _Loader(yaml.SafeLoader):
    """SafeLoader with two additions: a repeated key is an error, and the limits above hold."""

    def __init__(self, stream):
        super().__init__(stream)
        self._nodes = self._depth = 0
        self._known = {}                    # anchor -> [nodes, height], empty while the collection is being read
        self._heights = [0]                 # height of the collections being read, outermost first

    def compose_node(self, parent, index):
        event = self.peek_event()
        line = event.start_mark.line + 1
        nodes, height = 1, 1
        if isinstance(event, yaml.AliasEvent) and event.anchor in self._known:
            if not self._known[event.anchor]:
                raise SourceError(f"line {line}: alias '{event.anchor}' refers to a collection that contains it")
            nodes, height = self._known[event.anchor]
        if self._depth + height > MAX_DEPTH:
            raise SourceError(f"line {line}: nested more than {MAX_DEPTH} levels deep")
        before = self._nodes
        self._nodes += nodes
        if self._nodes > MAX_NODES:
            raise SourceError(f"line {line}: more than {MAX_NODES} values, counting each use of an alias")
        if isinstance(event, yaml.AliasEvent):
            self._heights[-1] = max(self._heights[-1], height)
            return super().compose_node(parent, index)
        size = []
        if event.anchor:
            self._known[event.anchor] = size
            self.anchors.pop(event.anchor, None)   # YAML allows an anchor again: it then stands for the later value
        self._depth += 1
        self._heights.append(0)
        node = super().compose_node(parent, index)
        height = self._heights.pop() + 1
        self._depth -= 1
        self._heights[-1] = max(self._heights[-1], height)
        size += [self._nodes - before, height]
        return node

    def compose_mapping_node(self, anchor):
        node = super().compose_mapping_node(anchor)   # merge keys are not expanded yet, so overriding one is fine
        first = {}
        for key, _ in node.value:
            if not isinstance(key, yaml.ScalarNode):
                continue
            line = key.start_mark.line + 1
            if key.tag not in _TEXT_KEYS:
                raise SourceError(f"line {line}: YAML reads this key as {self._describe(key)}, not as text; put the key in quotes")
            same = (key.tag, key.value)
            if same in first:
                raise SourceError(f"line {line}: key '{key.value}' is repeated, first used on line {first[same]}")
            first[same] = line
        return node

    def _describe(self, key):
        kind = key.tag.rpartition(":")[2]
        if kind == "bool":
            return "the boolean " + str(self.construct_yaml_bool(key)).lower()
        if kind in ("int", "float"):
            return f"the number {self.construct_object(key)}"
        return "null" if kind == "null" else "a date" if kind == "timestamp" else "a collection"

    def _date(self, node):
        raise SourceError(f"line {node.start_mark.line + 1}: YAML reads {node.value} as a date; put it in quotes")


_TEXT_KEYS = ("tag:yaml.org,2002:str", "tag:yaml.org,2002:merge")
_Loader.add_constructor("tag:yaml.org,2002:timestamp", _Loader._date)

# What each file must look like before anything can be read from it. "!" marks a required key.
# Kinds: any value, "list", "lists" (name -> list), and nested keys for a mapping, [a list of mappings]
# or {"*": a mapping of names to mappings, which may be empty}.
# Every key the compiler or the specification knows is here (compiler-logic.md, section 1.2). Any other is reported.
MODEL = {
    "project!": {"id!": "any", "name!": "any"},
    "actors": [{"id!": "any", "name!": "any", "ar": "list", "can": "list"}],
    "entities": [{"id!": "any", "name!": "any", "ar": "list", "attributes!": [
        {"name!": "any", "type!": "any", "required": "any", "min": "any", "max": "any", "pattern": "any", "values": "list",
         "target": "any", "ar": "list", "values_ar": "lists"}]}],
    "flows": [{"id!": "any", "entity!": "any", "state!": "any", "states!": "list", "initial!": "any", "terminal!": "list",
               "events": {"*": {"ar": "list"}}, "transitions!": [
                   {"from!": "any", "to!": "any", "event!": "any", "actor": "any", "if": "any"}]}],
    "terms": [{"id!": "any", "name!": "any", "definition!": "any", "ar": "list"}],
    "constants": {"*": {"ar": "list"}},
}
STORY = {"id": "any", "title": "any", "actor": "any", "goal": "any",   # reported elsewhere when missing
         "covers": "list", "uses": "list", "requires": "list", "rules": "lists", "ensures": "list", "acceptance": "list",
         "non_goals": "list"}
BRD = {"id!": "any", "title": "any", "version": "any",
       "sections": [{"id!": "any", "title": "any", "text": "any"}],
       "requirements": [{"id!": "any", "type": "any", "text": "any", "section": "any", "priority": "any", "status": "any",
                         "measure": "any"}],                           # its keys are checked by the schema
       "out_of_scope": "list"}


def check_shape(raw, shape, place):
    """Two lists of (place, message): required keys that are missing and values of the wrong kind; unknown keys."""
    out, unknown = [], []

    def visit(value, kind, name, path):
        def expect(cls, what):
            if not isinstance(value, cls):
                out.append((path, f"'{name}' must be a {what}"))
            return isinstance(value, cls)

        if kind == "list":
            expect(list, "list")
        elif kind == "lists":
            if expect(dict, "mapping"):
                for k, v in value.items():
                    visit(v, "list", k, f"{path}/{k}")
        elif isinstance(kind, list):
            if expect(list, "list"):
                for i, v in enumerate(value):
                    visit(v, kind[0], name, f"{path}[{i}]")
        elif isinstance(kind, dict) and "*" in kind:
            if expect(dict, "mapping"):
                for k, v in value.items():
                    if v:
                        visit(v, kind["*"], k, f"{path}/{k}")
        elif isinstance(kind, dict) and expect(dict, "mapping"):
            sep, known = "#" if path == place else "/", [k.rstrip("!") for k in kind]
            unknown.extend((f"{path}{sep}{k}", f"unknown key '{k}': its content is not read. Known keys here: {', '.join(known)}")
                           for k in value if k not in known)
            for k, sub in kind.items():
                key = k.rstrip("!")
                if k.endswith("!") and key not in value:
                    out.append((path, f"missing key '{key}'"))
                elif k.endswith("!") or value.get(key):
                    visit(value[key], sub, key, f"{path}{sep}{key}")

    visit(raw, shape, "", place)
    return out, unknown


def load_yaml(path):
    """One source file as a mapping."""
    try:
        text = path.read_text(encoding="utf-8")
    except UnicodeDecodeError:
        raise SourceError("not valid UTF-8") from None
    if len(text) > MAX_CHARS:
        raise SourceError(f"longer than {MAX_CHARS} characters")
    try:
        raw = yaml.load(text, _Loader)
    except yaml.MarkedYAMLError as exc:
        mark = exc.problem_mark or exc.context_mark
        raise SourceError(f"line {mark.line + 1}: " + ", ".join(x for x in (exc.context, exc.problem) if x)) from None
    except yaml.YAMLError as exc:
        raise SourceError(str(exc)) from None
    if not isinstance(raw, dict):
        raise SourceError("expected a mapping at the top level")
    return raw
