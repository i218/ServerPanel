import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))
import build_wiki as wiki


class WikiTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.source = self.root / "docs" / "Home.md"
        self.source.parent.mkdir()
        self.source.write_text("", encoding="utf-8")
        self.other = self.source.parent / "Друга сторінка.md"
        self.other.write_text("# Заголовок", encoding="utf-8")
        self.pages = {"Home": self.source, "Other": self.other}

    def test_links_resolve_with_unicode_query_and_anchor(self):
        self.assertEqual(
            wiki.rewrite_link("%D0%94%D1%80%D1%83%D0%B3%D0%B0%20%D1%81%D1%82%D0%BE%D1%80%D1%96%D0%BD%D0%BA%D0%B0.md?view=1#section", self.source, self.pages, self.root),
            wiki.WIKI + "/Other?view=1#section",
        )
        for target in ("https://example.org/a?q=1#b", "mailto:operator@example.org", "#heading", "?view=1"):
            with self.subTest(target=target):
                self.assertEqual(wiki.rewrite_link(target, self.source, self.pages, self.root), target)

    def test_repository_files_and_images_use_correct_hosts(self):
        (self.source.parent / "file name.txt").write_text("data", encoding="utf-8")
        self.assertEqual(wiki.rewrite_link("file%20name.txt#part", self.source, self.pages, self.root),
                         wiki.REPOSITORY + "/blob/main/docs/file%20name.txt#part")
        self.assertEqual(wiki.rewrite_link(self.other.name, self.source, self.pages, self.root, image=True),
                         "https://raw.githubusercontent.com/i218/ServerPanel/main/docs/%D0%94%D1%80%D1%83%D0%B3%D0%B0%20%D1%81%D1%82%D0%BE%D1%80%D1%96%D0%BD%D0%BA%D0%B0.md")
        self.assertEqual(wiki.rewrite_link(".", self.source, self.pages, self.root),
                         wiki.REPOSITORY + "/tree/main/docs")

    def test_code_examples_are_literal_but_broken_links_fail(self):
        example = '`[inline](missing.md)`\n\n~~~md\n[example](missing.md)\n~~~\n\n'
        self.source.write_text(example + "[real](missing.md)\n", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "Broken documentation link"):
            wiki.render(self.source, self.pages, self.root)
        self.source.write_text(example + "[real](<" + self.other.name + ">)\n", encoding="utf-8")
        rendered = wiki.render(self.source, self.pages, self.root)
        self.assertTrue(rendered.startswith(example))
        self.assertIn("[real](" + wiki.WIKI + "/Other)", rendered)
        self.source.write_text("[reference]: missing.md\n", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "Broken documentation link"):
            wiki.render(self.source, self.pages, self.root)

    def test_invalid_manifests_are_rejected(self):
        manifest = self.root / "pages.json"
        valid = []
        for slug in ("Home", "Home-RU", "_Sidebar", "_Footer"):
            path = self.source.parent / (slug + ".md")
            path.write_text(slug, encoding="utf-8")
            valid.append({"slug": slug, "source": "docs/" + path.name})
        manifest.write_text(json.dumps(valid), encoding="utf-8")
        self.assertEqual(len(wiki.load_pages(self.root, manifest)), 4)
        for bad in (
            {"slug": "home", "source": "docs/Home.md"},
            {"slug": "Duplicate", "source": "docs/Home.md"},
            {"slug": "Traversal", "source": "../outside.md"},
            {"slug": "Missing", "source": "docs/missing.md"},
        ):
            with self.subTest(bad=bad):
                manifest.write_text(json.dumps(valid + [bad]), encoding="utf-8")
                with self.assertRaises(ValueError):
                    wiki.load_pages(self.root, manifest)

    def test_real_cli_check_and_render(self):
        pages = wiki.build()
        self.assertEqual(len(pages), 26)
        command = [sys.executable, str(ROOT / "tools/build_wiki.py")]
        checked = subprocess.run(command + ["--check"], cwd=self.root, capture_output=True, text=True, check=True)
        self.assertIn("26", checked.stdout)
        self.assertEqual(list(self.root.iterdir()), [self.source.parent])
        output = self.root / "output"
        (output / ".git").mkdir(parents=True)
        metadata = output / ".git" / "sentinel"
        metadata.write_bytes(b"unchanged")
        sentinel = output / "keep.txt"
        sentinel.write_bytes(b"keep")
        subprocess.run(command + ["--output", str(output)], cwd=self.root, capture_output=True, text=True, check=True)
        self.assertEqual(metadata.read_bytes(), b"unchanged")
        self.assertEqual(sentinel.read_bytes(), b"keep")
        self.assertEqual({p.name: p.read_bytes() for p in output.glob("*.md")},
                         {name: content.encode("utf-8") for name, content in pages.items()})
