# Maintaining the GitHub Wiki

[Wiki](https://github.com/i218/ServerPanel/wiki) · [Русская главная](https://github.com/i218/ServerPanel/wiki/Home-RU)

The Wiki is a published view of versioned documentation. Existing protocol/account/relay/console/update guides remain canonical; introductory pages live here. `pages.json` maps each source to its stable Wiki slug. English is the default; Russian entry and operational pages are maintained alongside it. Console and update pages contain both languages.

## Prepare and validate

Requires Python 3.10+ with the standard library; no additional packages are needed.

```powershell
python tools/build_wiki.py --check
python -m unittest discover -s tests/release -v
git clone https://github.com/i218/ServerPanel.wiki.git releases/.staging-wiki/repo
python tools/build_wiki.py --output releases/.staging-wiki/repo
git -C releases/.staging-wiki/repo diff --check
git -C releases/.staging-wiki/repo diff --stat
```

If the clone already exists, inspect its status and fast-forward it from origin before rendering. Use a fresh ignored `releases/.staging-*` directory for a second clone. Rendering overwrites the mapped page filenames, never removes extra Wiki pages, and does not commit or push.

The builder resolves links against the original file: mapped guides become Wiki links, other files become repository links, images use raw URLs and code examples remain literal. A missing relative target fails validation. Credentials, working DBs, runtime logs and local paths are not inputs.

## Publish

1. Review rendered pages and links.
2. Commit/push the source documentation in the main repository.
3. In the Wiki clone, stage only generated Markdown, commit with a public/noreply identity, then push normally. Do not force-push.
4. Verify Home, Home-RU, sidebar navigation and representative guide links in the live Wiki.

Source commits and Wiki commits are separate. No application release/version bump is needed for documentation-only changes. The builder has no publish option and requires no new GitHub credential or token stored in the repository. Use existing authorized Git credentials.

## Русский

Wiki строится из исходных инструкций main; вводные страницы находятся в этой папке, соответствие страниц — в pages.json. Редактируйте исходник, проверьте `--check`, создайте файлы в отдельном клоне Wiki, просмотрите diff, затем сделайте обычный commit/push. Публикация исходников и Wiki — два отдельных шага. Код программы, её версия, рабочие базы и настройки этим не меняются.

Прямые правки с сайта Wiki попадут под замену при следующей сборке соответствующей страницы: сначала перенесите их в основной репозиторий. Генератор не удаляет чужие страницы. Секреты и персональные данные в документацию не добавляйте.
