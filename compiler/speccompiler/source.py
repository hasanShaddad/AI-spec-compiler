"""Reading the YAML sources. Errors name the file and the line."""
import yaml


class SourceError(Exception):
    """A source file cannot be read as written."""


class _Loader(yaml.SafeLoader):
    """SafeLoader keeps the last of two equal keys and drops the first without a word. Here it is an error."""

    def compose_mapping_node(self, anchor):
        node = super().compose_mapping_node(anchor)   # merge keys are not expanded yet, so overriding one is fine
        first = {}
        for key, _ in node.value:
            if not isinstance(key, yaml.ScalarNode):
                continue
            line = key.start_mark.line + 1
            same = (key.tag, key.value)
            if same in first:
                raise SourceError(f"line {line}: key '{key.value}' is repeated, first used on line {first[same]}")
            first[same] = line
        return node


def load_yaml(path, name):
    try:
        return yaml.load(path.read_text(encoding="utf-8"), _Loader)
    except (SourceError, yaml.YAMLError) as exc:
        raise SourceError(f"{name}: {exc}") from None
