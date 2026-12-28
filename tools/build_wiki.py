"""Render the GitHub Wiki from versioned documentation; never commits or pushes."""
import argparse
import json
import re
from pathlib import Path
from urllib.parse import quote, unquote, urlsplit

ROOT = Path(__file__).resolve().parents[1]
REPOSITORY = "https://github.com/i218/ServerPanel"
WIKI = REPOSITORY + "/wiki"
MANIFEST = ROOT / "docs/wiki/pages.json"
LINK = re.compile(r'(!?\[[^\]\n]*\]\()(<[^>\n]+>|[^\s)]+)(\s+"[^"\n]*")?(\))')
REFERENCE = re.compile(r'^(\s{0,3}\[[^\]]+\]:\s*)(<[^>]+>|\S+)(.*)$')


def load_pages(root=ROOT, manifest=None):
    root = Path(root).resolve()
    entries = json.loads(Path(manifest or root / "docs/wiki/pages.json").read_text(encoding="utf-8"))
    pages = {}
    sources = set()
    for entry in entries:
        slug, relative = entry["slug"], entry["source"]
        if not re.fullmatch(r"[A-Za-z0-9_-]+", slug) or slug.casefold() in {s.casefold() for s in pages}:
            raise ValueError("Invalid or duplicate wiki slug: " + slug)
        source = (root / relative).resolve()
        if not source.is_relative_to(root) or source.suffix != ".md" or not source.is_file() or source in sources:
            raise ValueError("Invalid, missing or duplicate wiki source: " + relative)
        pages[slug] = source
        sources.add(source)
    if not {"Home", "Home-RU", "_Sidebar", "_Footer"}.issubset(pages):
        raise ValueError("Wiki requires both home pages, sidebar and footer")
    return pages


def rewrite_link(target, source, pages, root=ROOT, image=False):
    """Resolve against the source file, preserving external URLs and fragments."""
    root = Path(root).resolve()
    target = target.removeprefix("<").removesuffix(">")
    parsed = urlsplit(target)
    if parsed.scheme or parsed.netloc or not parsed.path:
        return target
    destination = (Path(source).parent / unquote(parsed.path)).resolve()
    if not destination.is_relative_to(root) or not destination.exists():
        raise ValueError(f"Broken documentation link in {Path(source).name}: {target}")
    mapped = next((slug for slug, path in pages.items() if path == destination), None)
    if mapped and not image:
        result = WIKI + "/" + mapped
    else:
        relative = quote(destination.relative_to(root).as_posix(), safe="/")
        if image:
            result = "https://raw.githubusercontent.com/i218/ServerPanel/main/" + relative
        else:
            result = REPOSITORY + ("/tree/main/" if destination.is_dir() else "/blob/main/") + relative
    if parsed.query:
        result += "?" + parsed.query
    if parsed.fragment:
        result += "#" + parsed.fragment
    return result


def render(source, pages, root=ROOT):
    output = []
    fence = None
    for line in Path(source).read_text(encoding="utf-8-sig").splitlines(keepends=True):
        marker = re.match(r"^ {0,3}(`{3,}|~{3,})", line)
        if marker:
            token = marker[1]
            if fence is None:
                fence = token
            elif token[0] == fence[0] and len(token) >= len(fence):
                fence = None
            output.append(line)
            continue
        if fence:
            output.append(line)
            continue
        reference = REFERENCE.match(line)
        if reference:
            line = reference[1] + rewrite_link(reference[2], source, pages, root) + reference[3] + ("\n" if line.endswith("\n") else "")
        else:
            # Inline code is literal, including any Markdown-looking examples.
            parts = re.split(r"(`+[^`\n]*`+)", line)
            for i in range(0, len(parts), 2):
                parts[i] = LINK.sub(lambda m: m[1] + rewrite_link(m[2], source, pages, root, m[1].startswith("!")) + (m[3] or "") + m[4], parts[i])
            line = "".join(parts)
        output.append(line)
    return "".join(output).rstrip() + "\n"


def build(root=ROOT, manifest=None):
    pages = load_pages(root, manifest)
    return {slug + ".md": render(source, pages, root) for slug, source in pages.items()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--check", action="store_true", help="validate all sources and relative links without writing")
    mode.add_argument("--output", type=Path, help="render pages into a cloned wiki or a disposable directory")
    arguments = parser.parse_args()
    rendered = build()
    if arguments.output:
        directory = arguments.output.resolve()
        if directory == ROOT or directory.is_relative_to(ROOT / "docs") or ".git" in directory.parts:
            raise ValueError("Output must not overwrite repository sources or Git metadata")
        directory.mkdir(parents=True, exist_ok=True)
        for name, content in rendered.items():
            (directory / name).write_text(content, encoding="utf-8", newline="\n")
    print(f"Validated {len(rendered)} wiki pages" + (f"; rendered to {arguments.output}" if arguments.output else ""))


if __name__ == "__main__":
    main()
