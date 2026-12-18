#!/usr/bin/env bash
# The freshness gate (ADR-0009, curated class): a relative markdown link to a file that
# does not exist, or to a heading that file does not have, fails CI. This is the structural
# answer to the module-plan-v1.md class of rot — a doc may not reference what is not there.
# `--selftest` checks heading ids against the ids GitHub renders, plants every spelling of a
# broken link this gate reads, and fails unless each one is caught.
set -uo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
# Both checks run so a contributor sees everything wrong in one pass, and EITHER failing
# fails the gate. Until 2026-09-08 there was no `set -e` and no status collection, so only
# the LAST block's exit code survived: broken links and retired names were printed and then
# silently forgiven — while this file's own header claimed a broken link fails CI. Found by
# the maintainer stop-gate on the day it was written.
STATUS=0
python3 - "$ROOT" "${1:-}" <<'PY'
import html, os, re, sys, tempfile, unicodedata
from urllib.parse import unquote
root = sys.argv[1]
# A link is read in every spelling markdown has for one: inline `](target#frag)` with an
# optional `"…"`, `'…'` or `(…)` title, the angle form `](<target#frag>)`, a same-file
# `](#frag)`, a reference definition `[name]: target#frag` (never a footnote's `[^name]:`)
# and an HTML `href` in either quote. Until #591 only the first was read, and its fragment
# was thrown away, so a link to a heading that was renamed or never existed passed this
# gate. FAIL-CLOSED: outside
# code, every `](` must parse as an inline link and every `href=` as a quoted one; a
# spelling this gate cannot read is refused rather than skipped, so a spelling nobody has
# named yet is a red build, not a silent pass.
TITLE = r"(?:[ \t]+(?:\"[^\"\n]*\"|'[^'\n]*'|\([^)\n]*\)))?"
# A bare destination may hold parentheses when they balance (`p(1).md`, `#a(b)`), as
# CommonMark allows; one level is read. A deeper nesting, or an unbalanced one, matches no
# inline link, so the `](` sweep below refuses it: never a link to a target cut at `)`.
PAREN = r"\([^()\s]*\)"
inline = re.compile(
    r"\]\([ \t]*(?:<(?P<at>[^>#?\n]*)(?:\?[^>#\n]*)?(?P<af>#[^>\n]*)?>"
    r"|(?P<t>(?:[^()\s#?<>]|" + PAREN + r")*)(?:\?(?:[^()#\s]|" + PAREN + r")*)?"
    r"(?P<f>#(?:[^()\s]|" + PAREN + r")*)?)" + TITLE + r"[ \t]*\)")
# `[^label]: …` is a GitHub footnote definition, not a reference definition: its text is
# prose, and only the links inside it (read as inline links) are links. A bare `[^]:` is no
# footnote (its label is empty), so it is still read as a definition.
refdef = re.compile(
    r"^[ ]{0,3}\[(?!\^[^\]\n])[^\]\n]+\]:[ \t]*(?:<(?P<at>[^>#?\n]*)(?:\?[^>#\n]*)?(?P<af>#[^>\n]*)?>"
    r"|(?P<t>[^\s#?<>]*)(?:\?[^\s#]*)?(?P<f>#\S*)?)", re.M)
href = re.compile(r"\bhref=(?P<q>[\"'])(?P<t>[^\"'#?]*)(?:\?[^\"'#]*)?(?P<f>#[^\"']*)?(?P=q)", re.I)
fence_open = re.compile(r"^[ ]{0,3}(`{3,}|~{3,})(.*)$")
atx = re.compile(r"^[ ]{0,3}#{1,6}(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$")
setext_line = re.compile(r"^[ ]{0,3}(?:=+|-+)[ \t]*$")
not_paragraph = re.compile(r"^(?:[ ]{4}|\t|[ ]{0,3}(?:[-*+][ \t]|\d+[.)][ \t]|[>#|<]|(?:[-*_][ \t]*){3,}$))")
explicit = re.compile(r"<[A-Za-z][A-Za-z0-9-]*\s+(?:[^>]*?\s)?(?:id|name)=(?P<q>[\"'])(?P<v>[^\"'\n]+)(?P=q)")
code_span = re.compile(r"(?<!`)(`+)(?!`)(.+?)(?<!`)\1(?!`)")
emphasis = re.compile(r"(?<![^\W_])(_{1,3})(?=[^\s_])(.+?)(?<=[^\s_])\1(?![^\W_])")

def parts(m):
    g = m.groupdict()
    target = g.get("at") if g.get("at") is not None else (g.get("t") or "")
    frag = g.get("af") if g.get("af") is not None else g.get("f")
    return target, frag

def unfence(text):
    # CommonMark's fence: closed only by a run of the SAME character at least as long as
    # the opener, and open to the end of the file when nothing closes it. Lines inside are
    # blanked, not removed, so what follows a fence still starts a new paragraph.
    out, opened = [], None
    for line in text.split("\n"):
        m = fence_open.match(line)
        if opened is None:
            if m and not (m.group(1)[0] == "`" and "`" in m.group(2)):
                opened = m.group(1)
                out.append("")
                continue
            out.append(line)
        else:
            if m and m.group(1)[0] == opened[0] and len(m.group(1)) >= len(opened) and not m.group(2).strip():
                opened = None
            out.append("")
    return "\n".join(out)

def uncomment(text):
    # An HTML comment renders nothing, so a heading or an id inside one is no anchor.
    # An unclosed comment runs to the end of the file, as it does in a browser.
    return re.sub(r"<!--.*?(?:-->|\Z)", lambda m: "\n" * m.group(0).count("\n"), text, flags=re.S)

def blank_code(text):
    # An inline code span is not a link: blanked to the same length, so positions hold.
    return code_span.sub(lambda m: " " * len(m.group(0)), text)

def slug(text):
    # GitHub's heading id is taken from the RENDERED text: links and images become their
    # text, code spans keep their content literally, emphasis delimiters go (an intraword
    # `snake_case` underscore stays), entities are decoded and escapes resolved. Then it
    # is lower-cased, every character that is not a letter, a digit, a mark, a space, `-`
    # or `_` is dropped, and each space becomes a `-`.
    keep = []
    def protect(m):
        keep.append(m.group(2).strip() if m.group(2).strip() else m.group(2))
        return f"\x02{len(keep) - 1}\x03"
    text = code_span.sub(protect, text)
    text = re.sub(r"!?\[([^\]]*)\]\([^)]*\)", r"\1", text)
    text = re.sub(r"!?\[([^\]]*)\]\[[^\]]*\]", r"\1", text)
    text = re.sub(r"<[^>]+>", "", text)
    text = text.replace("\\_", "\x00")
    while True:
        stripped = emphasis.sub(r"\2", text)
        if stripped == text:
            break
        text = stripped
    text = re.sub(r"\\([!-/:-@\[-`{-~])", r"\1", html.unescape(text)).replace("\x00", "_")
    text = re.sub(r"\x02(\d+)\x03", lambda m: keep[int(m.group(1))], text).strip().lower()
    kept = [c for c in text if c in " -_" or unicodedata.category(c)[0] in "LNM"]
    return "".join(kept).replace(" ", "-")

anchor_cache = {}
def anchors(path):
    if path not in anchor_cache:
        text = open(path, encoding="utf-8", errors="replace").read()
        text = uncomment(unfence(text))
        lines = text.split("\n")
        found, seen = set(), {}
        def emit(title):
            s = slug(title or "")
            if not s:
                return
            n = seen.get(s, 0)
            seen[s] = n + 1
            found.add(s if n == 0 else f"{s}-{n}")
        for i, line in enumerate(lines):
            m = atx.match(line)
            if m:
                emit(m.group(1))
            elif (line.strip() and i + 1 < len(lines) and setext_line.match(lines[i + 1])
                  and (i == 0 or not lines[i - 1].strip()) and not not_paragraph.match(line)):
                # A one-line paragraph underlined by `===` or `---` is a setext heading. A
                # longer paragraph is not modelled, so a link to it is refused (fail-closed).
                emit(line.strip())
        found.update(m.group("v") for m in explicit.finditer(text))
        anchor_cache[path] = found
    return anchor_cache[path]

def check(root, scopes):
    broken = []
    for scope in scopes:
        full = os.path.join(root, scope)
        files = []
        if os.path.isfile(full):
            files = [full]
        else:
            skip = {"node_modules", "bin", "obj", "dist", ".pnpm"}
            for base, dirs, names in os.walk(full):
                dirs[:] = [d for d in dirs if d not in skip]
                files += [os.path.join(base, n) for n in names if n.endswith(".md")]
        for f in files:
            text = open(f, encoding="utf-8", errors="replace").read()
            rel = os.path.relpath(f, root)
            # A file is checked everywhere, code included, as it always was; a fragment
            # only outside code, where a heading example is not a link.
            body = blank_code(unfence(text))
            read = {inline: set(), href: set()}
            for in_body, pattern in [(b, p) for b in (False, True) for p in (inline, refdef, href)]:
                for m in pattern.finditer(body if in_body else text):
                    if in_body and pattern in read:
                        read[pattern].add(m.start())
                    target, frag = parts(m)
                    where = f"{rel}: -> {target}{frag or ''}"
                    if target.startswith(("http://", "https://", "mailto:", "/")):
                        continue
                    resolved = f if target == "" else os.path.normpath(os.path.join(os.path.dirname(f), unquote(target)))
                    if not os.path.exists(resolved):
                        broken.append(where)
                        continue
                    if frag is None or not in_body:
                        continue
                    # Fail-closed: a fragment is accepted only where it can be proven to
                    # land — a heading or an explicit id/name of a markdown file, or
                    # GitHub's line anchor (L12, L12-L20) on any other file. Anything else
                    # (an empty fragment, a fragment on a directory, an unknown heading)
                    # is broken.
                    frag = unquote(frag[1:])
                    if os.path.isdir(resolved) or frag == "":
                        broken.append(where)
                    elif resolved.endswith(".md"):
                        if frag not in anchors(resolved):
                            broken.append(where)
                    elif not re.fullmatch(r"L\d+(?:-L\d+)?", frag):
                        broken.append(where)
            for m in re.finditer(r"\]\(", body):
                if m.start() not in read[inline]:
                    line = body.count("\n", 0, m.start()) + 1
                    broken.append(f"{rel}:{line}: a link this gate cannot read: {body[m.start():m.start() + 60].splitlines()[0]}")
            for m in re.finditer(r"\bhref=", body, re.I):
                if m.start() not in read[href]:
                    line = body.count("\n", 0, m.start()) + 1
                    broken.append(f"{rel}:{line}: an href this gate cannot read: {body[m.start():m.start() + 60].splitlines()[0]}")
    return sorted(set(broken))

if sys.argv[2:] == ["--selftest"]:
    # The clean fixture holds one heading per rule GitHub uses to give it an id, each with
    # the id GitHub renders for it, and one link of every spelling that must pass. Then
    # every spelling of a broken link is planted once, and each must be reported. A gate
    # whose fixtures are not red without it proves nothing.
    with tempfile.TemporaryDirectory() as t:
        os.makedirs(os.path.join(t, "docs"))
        # heading as written -> the id GitHub renders for it
        ids = {
            "# Title": "title",
            "## D3 — Support window (honest)": "d3--support-window-honest",
            "## Dup": "dup",
            "## Dup ": "dup-1",
            "## _Italic_ word": "italic-word",
            "## __Bold__ and **strong** and *em*": "bold-and-strong-and-em",
            "## snake_case name": "snake_case-name",
            "## Escaped \\_under\\_": "escaped-_under_",
            "## The `code_span_` here": "the-code_span_-here",
            "## A & B": "a--b",
            "## C &amp; D": "c--d",
            "## See [the guide](x.md) now": "see-the-guide-now",
            "## Closed heading ##": "closed-heading",
            "Setext one\n==========": "setext-one",
            "Setext two\n----------": "setext-two",
            "<h2 id=\"html-id\">Shown</h2>": "html-id",
            "<a name='single-quoted'></a>": "single-quoted",
            "<a id=\"explicit\"></a> <a data-id=\"decoy\"></a>": "explicit",
            "<a id=\"paren(id)\"></a>": "paren(id)",
        }
        open(os.path.join(t, "docs", "target.md"), "w").write(
            "---\ntitle: front matter\n---\n" + "\n\n".join(ids) + "\n\n"
            "```md\n## Fenced heading\n<a id=\"fenced-id\"></a>\n```\n\n"
            "````\n```\n## In long fence\n````\n\n"
            "```\n## In shorter fence\n`````\n\n## After a longer closer\n\n"
            "<!--\n## Commented\n-->\n\n"
            "Paragraph line\nand a second\n---\n\n"
            "~~~\n## After unclosed\n")
        open(os.path.join(t, "docs", "code.txt"), "w").write("x\n")
        open(os.path.join(t, "docs", "x.md"), "w").write("# X\n")
        open(os.path.join(t, "docs", "paren(1).md"), "w").write("# Paren\n")
        open(os.path.join(t, "docs", "clean.md"), "w").write(
            "# Clean\n" + " ".join(f"[{n}](target.md#{i})" for n, i in enumerate(ids.values())) + "\n"
            "[a](target.md#after-a-longer-closer) [a2](target.md) [f](#clean) [g](code.txt#L3-L5) [j](https://x/y#z) [s]( target.md#title )\n"
            "[t](target.md#title \"t\") [u](target.md#title 't') [v](target.md#title (t)) [w](<target.md#title>)\n"
            "[h]: target.md#dup\n<a href=\"target.md#title\">i</a> <a href='target.md#title'>i</a>\n"
            "[p](paren(1).md) [p2](paren(1).md#paren) [p3](target.md?q=(1)#title)\n"
            "A footnote[^1] and another[^2].\n\n"
            "[^1]: The footnote text, see the note.\n"
            "   [^2]: x.md is described here, and [the guide](x.md#x) is linked.\n"
            "[^long-label]: <nope.md> is prose in a footnote, not a destination.\n"
            "`[not](a link#x)` and `href=nothing`\n"
            "```md\n[k](target.md#fenced-example)\n```\n")
        planted = {
            "missing file": "[x](nope.md)",
            "unknown heading": "[x](target.md#no-such-anchor)",
            "unknown same-file heading": "[x](#no-such-anchor)",
            "a heading only inside a code fence": "[x](target.md#fenced-heading)",
            "an id only inside a code fence": "[x](target.md#fenced-id)",
            "a heading inside a fence closed by a longer run": "[x](target.md#in-long-fence)",
            "a heading inside a fence closed by a longer closer": "[x](target.md#in-shorter-fence)",
            "a heading inside a fence left open to the end of the file": "[x](target.md#after-unclosed)",
            "a heading inside an HTML comment": "[x](target.md#commented)",
            "a multi-line setext paragraph, not modelled": "[x](target.md#and-a-second)",
            "front matter is not a heading": "[x](target.md#title-front-matter)",
            "emphasis delimiters kept in the slug": "[x](target.md#_italic_-word)",
            "an entity's letters kept in the slug": "[x](target.md#c-amp-d)",
            "a duplicate suffix that does not exist": "[x](target.md#dup-2)",
            "an empty fragment": "[x](target.md#)",
            "a fragment on a directory": "[x](.#title)",
            "a non-line fragment on a non-markdown file": "[x](code.txt#title)",
            "a reference definition to a missing heading": "[x]: target.md#no-such-anchor",
            "a reference definition to a missing file": "[x]: nope.md",
            "an angle reference definition to a missing heading": "[x]: <target.md#no-such-anchor>",
            "an HTML href to a missing heading": "<a href=\"target.md#no-such-anchor\">x</a>",
            "an HTML href to a missing file": "<a href=\"nope.md\">x</a>",
            "a single-quoted href to a missing heading": "<a href='target.md#no-such-anchor'>x</a>",
            "a single-quoted href to a missing file": "<a href='nope.md'>x</a>",
            "an unquoted href": "<a href=target.md#title>x</a>",
            "a titled link to a missing heading": "[x](target.md#no-such-anchor \"title\")",
            "a single-quoted title to a missing heading": "[x](target.md#no-such-anchor 'title')",
            "a parenthesised title to a missing heading": "[x](target.md#no-such-anchor (title))",
            "an angle-bracket link to a missing heading": "[x](<target.md#no-such-anchor>)",
            "an angle-bracket link with a space to a missing file": "[x](<no such.md>)",
            "a link with leading whitespace to a missing heading": "[x]( target.md#no-such-anchor)",
            "a link this gate cannot read": "[x](target.md#title \"unterminated)",
            "an attribute that only ends in id": "[x](target.md#decoy)",
            "a missing file inside a code fence": "```\n[x](nope.md)\n```",
            "a link inside a footnote to a missing file": "[^1]: see [the guide](missing.md)",
            "a link inside an indented footnote to a missing heading": "   [^n]: see [the guide](target.md#no-such-anchor)",
            "balanced parentheses to a missing file": "[x](nope(1).md)",
            "balanced parentheses in a fragment to a missing heading": "[x](target.md#a(b))",
            "parentheses nested deeper than this gate reads": "[x](paren((1)).md)",
            "unbalanced parentheses in a destination": "[x](paren(1.md)",
            "a query with parentheses before a missing heading": "[x](target.md?q=(1)#no-such-anchor)",
            "a reference definition whose label is a bare caret": "[^]: nope.md",
        }
        failed = []
        if check(t, ["docs"]):
            failed.append(f"the clean fixture is reported: {check(t, ['docs'])}")
        for name, line in planted.items():
            path = os.path.join(t, "docs", "planted.md")
            open(path, "w").write(f"# Planted\n\n{line}\n")
            anchor_cache.clear()
            if not check(t, ["docs"]):
                failed.append(f"not caught: {name} ({line})")
            os.remove(path)
        if failed:
            print("── docs freshness selftest: FAILED")
            for f in failed:
                print(f"  {f}")
            sys.exit(1)
        print(f"── docs freshness selftest: {len(ids)} heading ids and every passing spelling accepted, "
              f"{len(planted)} planted links caught")
        sys.exit(0)

scopes = ["README.md", "CLAUDE.md", "docs", "samples", "schemas", "evals",
          "packages", "analyzers", "rulesets", "skills", "tools", "ui"]
broken = check(root, scopes)
if broken:
    print("── docs freshness: BROKEN relative links or anchors:")
    for b in broken:
        print(f"  {b}")
    sys.exit(1)
print("── docs freshness: all relative links and their anchors resolve")

# RETIRED NAMES. A tool we no longer use may not quietly reappear in the docs, the
# schema or the templates: the strategy documents carried "WireMock" for four months
# after Mockifyr had overtaken it on every axis we care about, and every reader of
# foundation.md was told to reach for it. Removing a name once is a cleanup; keeping it
# gone is a gate. Add a name here the day a decision retires it.
retired = {
    "wiremock": "Mockifyr is the mock system (foundation.md 5.1, decided 2026-07-28)",
}
exts = {".md", ".json", ".yaml", ".yml", ".cs", ".ts", ".tsx", ".sh", ".props", ".csproj"}
skip = {"node_modules", "bin", "obj", "dist", ".pnpm", ".git", ".next"}
offences = []
for base, dirs, names in os.walk(root):
    dirs[:] = [d for d in dirs if d not in skip]
    for name in names:
        path = os.path.join(base, name)
        if os.path.splitext(name)[1] not in exts or os.path.samefile(path, os.path.join(root, "scripts/docs-freshness.sh")):
            continue
        text = open(path, encoding="utf-8", errors="replace").read().lower()
        for word, why in retired.items():
            if word in text:
                offences.append(f"{os.path.relpath(path, root)}: '{word}' is retired — {why}")
if offences:
    print("── retired names: a name we stopped using is back:")
    for o in offences:
        print(f"  {o}")
    sys.exit(1)
print("── retired names: none of the retired tools are mentioned")
PY
STATUS=$(( STATUS + $? ))
# `--selftest` runs the link check against its planted fixtures, then block 3's reading of
# `new <kind>` against its own (below), and nothing else.

# ── INVENTORY SYNC (#174): every public surface is NAMED where readers look for it, and
#    every numeric claim about a surface matches reality. Same contract as the tests:
#    "the docs are stale" is a RED state, never a silent one.
python3 - "$ROOT" "${1:-}" <<'PY'
import os, re, sys
root = sys.argv[1]
fail = []
def read(*parts):
    path = os.path.join(root, *parts)
    return open(path, encoding="utf-8", errors="replace").read() if os.path.exists(path) else ""

# `new <kind>` is decided in NewCommand.cs, in two shapes: `kind is "service" or "gateway"`
# tests and the arms of `kind switch { "solution" => "goldpath-solution", … }`. Until #643
# block 3 read only a test's FIRST name and none of the arms, so `new worker` — an arm and
# nothing else — could leave the CLI reference with the gate green (open-threads T65).
# FAIL-CLOSED: the kind is `Run`'s parameter `kind`, and every use of it must be one this
# reader understands — its declaration, an interpolation hole, an argument in a statement holding
# no lowercase literal, an `is` chain of names (across lines too), or a `kind switch` whose every
# arm is `"name" (or "name")* =>` or the discard `_ =>`. Any other use (`==`, `is not`, `.Equals`,
# `switch (kind)`, a guarded arm, a pattern, an alias) is refused with its line, and so is a
# parameter by another name and a raw string literal, so a shape nobody has named yet is a red
# build, not a silent pass. Comments and the prose of string literals are blanked first, so the
# word "kind" in a message or a doc comment is not code. An argument is handed on only into a
# plain call to a method declared in this file with `string kind` in that position, whose body
# this reader then reads too; a call into anything else (`TemplateFor(string k)`, `TryGetValue`,
# `Contains`, a constructor, a callee in another file) is refused, since the kind would be decided
# where nobody reads it. A literal that is exactly `"kind"` is kept as code like any lowercase
# name, so it is refused as a use this reader does not understand: a false red, never a silent pass.
NAME = r'"[a-z][a-z0-9-]*"'
KIND_CHAIN = re.compile(r'\s+is\s+(' + NAME + r'(?:\s+or\s+' + NAME + r')*)(?!\s*(?:or|and)\b)')
KIND_ARM = re.compile(r'^\s*(' + NAME + r'(?: or ' + NAME + r')*) => ')
def code_only(text):
    """`text` with comments and the prose of string literals blanked (line breaks kept), so `kind` is
    read only where it is code. A literal that is exactly a lowercase name is kept, since that is what a
    kind is compared to, and an interpolation hole stays code. Returns (code, refusals): a raw string
    literal is refused, because this reader does not lex one."""
    out, refused, n = [], [], len(text)
    blank = lambda s: re.sub(r"[^\n]", " ", s)
    def code(i, in_hole):
        depth = 0
        while i < n:
            c = text[i]
            if text.startswith("//", i):
                j = text.find("\n", i)
                j = n if j < 0 else j
                out.append(blank(text[i:j])); i = j; continue
            if text.startswith("/*", i):
                j = text.find("*/", i + 2)
                j = n if j < 0 else j + 2
                out.append(blank(text[i:j])); i = j; continue
            opener = re.compile(r'(?:\$@|@\$|\$|@)?"').match(text, i)
            if opener:
                if text.startswith('"""', opener.end() - 1):
                    refused.append("a raw string literal (`\"\"\"`), which this gate does not read")
                    j = text.find('"""', opener.end() + 2)
                    j = n if j < 0 else j + 3
                    out.append(blank(text[i:j])); i = j; continue
                i = string(opener.end(), opener.group(0)); continue
            char = re.compile(r"'(?:\\.|[^'\\\n])*'").match(text, i)
            if char:
                out.append(blank(char.group(0))); i = char.end(); continue
            if in_hole:
                if c == "{":
                    depth += 1
                elif c == "}":
                    if depth == 0:
                        return i
                    depth -= 1
            out.append(c); i += 1
        return i
    def string(i, opener):
        interpolated, verbatim = "$" in opener, "@" in opener
        mark, prose = len(out), []
        out.append(opener)
        while i < n:
            c = text[i]
            if verbatim and text.startswith('""', i):
                out.append("  "); prose.append('""'); i += 2; continue
            if not verbatim and c == "\\" and i + 1 < n:
                out.append(blank(text[i:i + 2])); prose.append(text[i:i + 2]); i += 2; continue
            if c == '"':
                out.append('"'); i += 1; break
            if interpolated and (text.startswith("{{", i) or text.startswith("}}", i)):
                out.append("  "); prose.append(text[i:i + 2]); i += 2; continue
            if interpolated and c == "{":
                out.append("{"); prose.append(None)
                i = code(i + 1, True)
                if i < n:
                    out.append("}"); i += 1
                continue
            out.append(blank(c)); prose.append(c); i += 1
        literal = "".join(p for p in prose if p is not None)
        if not interpolated and not verbatim and None not in prose and re.fullmatch(r"[a-z][a-z0-9-]*", literal):
            out[mark + 1:mark + 1 + len(literal)] = list(literal)    # a name: kept as written
        return i
    code(0, False)
    return "".join(out), refused

def new_command_kinds(source):
    text, unread = code_only(source)
    kinds, arm_spans = set(), []
    if not re.search(r'\bRun\(string kind\b', text):
        unread.append("no `Run(string kind, …)`: the kind is decided under another name")
    for m in re.finditer(r'\bkind switch\s*\{', text):
        depth, i = 1, m.end()
        while i < len(text) and depth:
            depth += {"{": 1, "}": -1}.get(text[i], 0)
            i += 1
        arm_spans.append((m.start(), i))
        for arm in text[m.end():i - 1].splitlines():
            if not arm.strip() or re.match(r'^\s*_ => ', arm):
                continue
            a = KIND_ARM.match(arm)
            if a:
                kinds.update(re.findall(r'"([a-z][a-z0-9-]*)"', a.group(1)))
            else:
                unread.append(f"switch arm `{arm.strip()}`")
    for m in re.finditer(r'\bkind\b', text):
        at = m.start()
        line_start = text.rfind("\n", 0, at) + 1
        line_end = text.find("\n", at) if text.find("\n", at) >= 0 else len(text)
        line, before, after = source[line_start:line_end], text[line_start:at], text[m.end():line_end]
        if any(s == at for s, _ in arm_spans):
            continue                                   # `kind switch`: its arms are read above
        if re.search(r'\bstring\s+$', before) or (before.endswith("{") and after.startswith("}")):
            continue                                   # the declaration, an interpolation hole
        chain = KIND_CHAIN.match(text, m.end())
        if chain:
            kinds.update(re.findall(r'"([a-z][a-z0-9-]*)"', chain.group(1)))
            continue
        # The statement around this use: from the last `;`, `{` or `}` to the next `;` or `{`.
        start = max(text.rfind(c, 0, at) for c in ";{}") + 1
        ends = [e for e in (text.find(c, m.end()) for c in ";{") if e >= 0]
        statement = text[start:min(ends) if ends else len(text)]
        if re.match(r'\s*[,)]', after) and not re.search(NAME, statement) and handed_to_reader(text, at):
            continue                                   # handed on to a callee this reader also reads
        unread.append(f"`{line.strip()}`")
    return kinds, unread

def top_level_split(s):
    """`s` split at its top-level commas (not inside (), [], {} or <>)."""
    parts, depth, last = [], 0, 0
    for i, c in enumerate(s):
        depth += {"(": 1, "[": 1, "{": 1, "<": 1, ")": -1, "]": -1, "}": -1, ">": -1}.get(c, 0)
        if c == "," and depth == 0:
            parts.append(s[last:i]); last = i + 1
    parts.append(s[last:])
    return parts

def handed_to_reader(text, at):
    """True when the `kind` at `at` is a positional argument of a plain call to a method declared in
    this same file whose parameter in that position is `string kind`: the kind then keeps its name in
    the callee's body, where this reader reads every use of it. Any other call (a member call such as
    `Templates.TryGetValue(kind, …)` or `Kinds.Contains(kind)`, a constructor, a generic call, a
    callee declared elsewhere, or one that renames the parameter, `TemplateFor(string k)`) would let
    the kind be decided where this reader never looks, so it is refused (#643, verifier on #645)."""
    depth, i = 0, at - 1
    while i >= 0:
        c = text[i]
        if c in ")]}":
            depth += 1
        elif c in "([{":
            if depth == 0:
                break
            depth -= 1
        i -= 1
    if i < 0 or text[i] != "(":
        return False
    callee = re.search(r'(?:^|[^\w.])(new\s+)?([A-Za-z_]\w*)\s*$', text[:i])
    if not callee or callee.group(1) or callee.group(2) in ("switch", "if", "while", "for", "foreach", "nameof", "using", "lock", "catch", "return"):
        return False
    position = len(top_level_split(text[i + 1:at]))
    for decl in re.finditer(r'\b' + re.escape(callee.group(2)) + r'\s*\(([^()]*)\)', text):
        params = top_level_split(decl.group(1))
        if len(params) >= position and re.fullmatch(r'\s*string\s+kind\s*', params[position - 1]):
            return True
    return False

if sys.argv[2:] == ["--selftest"]:
    def arms(*lines):
        return "static int Run(string kind)\n{\nvar template = kind switch\n{\n" + "".join(f"    {l}\n" for l in lines) + \
               "    _ => throw new CliUsageException($\"unknown kind '{kind}'\"),\n};\n"
    clean = ('public static int Run(string kind, IReadOnlyList<string> rest)\n{\n'
             '    /// <summary>Maps the kind to its template; a kind == "x" here is prose.</summary>\n'
             '    /* if (kind == "edge") was the old shape */\n'
             '    error.WriteLine("goldpath: an unknown kind is refused");\n'
             '    if (kind is "service" or "gateway")\n    {\n        RejectUnknownFlags(kind, rest);\n    }\n'
             '    if (kind is "service") { }\n'
             + arms('"solution" => "goldpath-solution",', '"worker" => "goldpath-worker",') +
             '    var message = $"goldpath new {kind} does not take that";\n}\n'
             'private static void RejectUnknownFlags(string kind, IReadOnlyList<string> rest)\n{\n'
             '    throw new CliUsageException($"goldpath new {kind} does not take that");\n}\n')
    read_as = {
        "the current shape": (clean, {"solution", "worker", "service", "gateway"}),
        "a switch arm and no test": (arms('"worker" => "goldpath-worker",'), {"worker"}),
        "every name of an `is` chain": ('Run(string kind) { if (kind is "service" or "gateway" or "edge") { } }', {"service", "gateway", "edge"}),
        "an `is` chain across lines": ('Run(string kind) {\n    if (kind is "service"\n        or "gateway") { } }', {"service", "gateway"}),
        "an arm naming two kinds": (arms('"solution" or "app" => "goldpath-solution",'), {"solution", "app"}),
        "a hand-off into a callee declared here, whose body is read": (
            'Run(string kind, IReadOnlyList<string> rest) { var t = TemplateFor(rest, kind); }\n'
            'static string TemplateFor(IReadOnlyList<string> rest, string kind) => kind switch\n{\n'
            '    "edge" => "goldpath-edge",\n    _ => "",\n};\n', {"edge"}),
    }
    refused = {
        "an equality test": 'if (kind == "edge") { }',
        "an inequality test": 'if (kind != "edge") { }',
        "a negated pattern": 'if (kind is not "edge") { }',
        "a parenthesised pattern": 'if (kind is ("edge" or "hub")) { }',
        "a chain continued by a non-name": 'if (kind is "edge" or { Length: 3 }) { }',
        "a chain continued by a non-name on the next line": 'if (kind is "edge"\n    or { Length: 3 }) { }',
        "an instance Equals": 'if (kind.Equals("edge")) { }',
        "a static Equals": 'if (string.Equals(kind, "edge", StringComparison.Ordinal)) { }',
        "a static Equals across lines": 'if (string.Equals(\n    "edge",\n    kind)) { }',
        "a switch statement": 'switch (kind)\n{\n    case "edge": break;\n}',
        "a switch statement across lines": 'switch (\n    kind)\n{\n    case "edge": break;\n}',
        "a guarded switch arm": arms('"edge" when rest.Count > 0 => "goldpath-edge",'),
        "a switch arm on a pattern": arms('{ Length: 4 } => "goldpath-edge",'),
        "an arm split across lines": arms('"edge" or', '"hub" => "goldpath-edge",'),
        "a comparison inside an arm's value": arms('"edge" => kind == "hub" ? "goldpath-hub" : "goldpath-edge",'),
        "an argument beside a literal": 'Dispatch(kind, "edge");',
        "an argument beside a literal on the next line": 'Dispatch(kind,\n    "edge");',
        "a comparison in an interpolation hole": 'var m = $"{(kind == "edge" ? 1 : 0)}";',
        "a raw string literal": 'var m = """\n    kind\n    """;',
        "an alias": 'var k = kind;\nif (k == "edge") { }',
        "the parameter under another name": 'public static int Run(string type) { var t = type switch { "edge" => "goldpath-edge", _ => "" }; }',
        # A hand-off is read only into a callee declared here with `string kind` in that position
        # (verifier on #645: P1, P2, P8 and their kin passed silently before).
        "a hand-off to a callee renaming the parameter": 'var t = TemplateFor(kind);\n}\nstatic string TemplateFor(string k) => k switch { "edge" => "goldpath-edge", _ => "" };\n{',
        "a hand-off to a dictionary lookup": 'Templates.TryGetValue(kind, out var t);\n}\nstatic readonly Dictionary<string, string> Templates = new() { ["edge"] = "goldpath-edge" };\n{',
        "a hand-off to a set's Contains": 'if (Kinds.Contains(kind)) { }\n}\nstatic readonly HashSet<string> Kinds = ["edge"];\n{',
        "a hand-off to a callee declared elsewhere": 'var t = Templates.For(kind);',
        "a hand-off to a constructor": 'var t = new KindTemplate(kind);',
        "a hand-off to a generic callee": 'var t = Lookup<string>(kind);',
        "a hand-off in the wrong position": 'Check(rest, kind);\n}\nstatic void Check(string kind, IReadOnlyList<string> rest) { }\n{',
        "a hand-off as a named argument": 'Check(kind: kind);\n}\nstatic void Check(string kind) { }\n{',
        "a hand-off inside a lambda": 'var f = () => Pick(kind);',
    }
    failed = []
    for name, (text, expected) in read_as.items():
        kinds, unread = new_command_kinds(text)
        if kinds != expected or unread:
            failed.append(f"{name}: read {sorted(kinds)}, refused {unread}; expected {sorted(expected)} and nothing refused")
    for name, text in refused.items():
        if "Run(string" not in text:
            text = f"static int Run(string kind)\n{{\n{text}\n}}\n"    # refused for its own shape
        kinds, unread = new_command_kinds(text)
        if not unread:
            failed.append(f"not refused: {name} (read {sorted(kinds)})")
    if failed:
        print("── new <kind> reader selftest: FAILED")
        for f in failed:
            print(f"  {f}")
        sys.exit(1)
    print(f"── new <kind> reader selftest: {len(read_as)} shapes read, {len(refused)} unreadable shapes refused")
    sys.exit(0)

# 1. Every package is on the live capability ledger.
ledger = read("docs", "strategy", "coverage-matrix.md")
packages = sorted(d for d in os.listdir(os.path.join(root, "packages"))
                  if d.startswith("Goldpath.") and os.path.isdir(os.path.join(root, "packages", d)))
# The matrix speaks capability SHORT names ("Idempotency"); providers ride their base
# capability's row ("Locking" covers Locking.SqlServer). Either spelling satisfies.
for package in packages:
    short = package.removeprefix("Goldpath.")
    base = short.split(".")[0]
    if package not in ledger and short not in ledger and base not in ledger:
        fail.append(f"package {package} missing from docs/strategy/coverage-matrix.md")

# 2. A doc that COUNTS packages must count them correctly (packages/README said 19 while
#    23 existed — found by this gate's first run).
readme = read("packages", "README.md")
for claim in re.findall(r"(\d+)\s+packages", readme):
    if int(claim) != len(packages):
        fail.append(f"packages/README.md claims {claim} packages; there are {len(packages)}")

# 3. Every CLI verb the dispatcher knows is in the CLI reference.
dispatch = read("tools", "Goldpath.Cli", "CliRunner.cs")
verbs = set()
for m in re.finditer(r'\["([a-z]+)"(?:, "([a-z]+)")?', dispatch):
    verbs.add(m.group(1) if not m.group(2) else f"{m.group(1)} {m.group(2)}")
# Bare `new` is the wizard, a verb of its own. Until #643 a line here dropped it only when the
# set happened to join with "new" before another verb, so the count moved with Python's hash seed.
# The dispatcher hands `new <kind>` and `db <verb>` to their commands as VARIABLES, so the
# regex above never saw the kinds and the sub-verbs — a new kind or a new db verb could
# ship undocumented (closure audit 2026-09-05). Read them where they are decided.
new_kinds, unread = new_command_kinds(read("tools", "Goldpath.Cli", "NewCommand.cs"))
verbs.update(f"new {kind}" for kind in new_kinds)
fail.extend(f"tools/Goldpath.Cli/NewCommand.cs decides a kind in a shape this gate cannot read: {u}"
            for u in unread)
db_command = read("tools", "Goldpath.Cli", "DbCommand.cs")
for verb in re.findall(r'^\s+"([a-z]+)" => ', db_command, re.M):
    verbs.add(f"db {verb}")
verbs.discard("db")   # the bare dispatcher entry — its sub-verbs are the documented surface
reference = read("docs", "guide", "cli-reference.md")
for verb in sorted(verbs):
    if f"goldpath {verb}" not in reference:
        fail.append(f"CLI verb 'goldpath {verb}' missing from docs/guide/cli-reference.md")

# 4. Every golden-manifest shape (.github/gm-shapes.yml — the nightly runs them all) is a
#    row of the golden-manifests doc's §6 table, every row there is a shape, and the doc's
#    "Runs" column says PR exactly for the shapes marked `pr: true` (open-threads T30: the
#    PR-time subset is chosen by coverage, and the doc is where the choice is argued).
shapes_text = read(".github", "gm-shapes.yml")
gm_doc = read("docs", "strategy", "golden-manifests-v1.md")
shapes = {}
for block in re.split(r"\n  - name: ", shapes_text)[1:]:
    name = block.split("\n", 1)[0].strip()
    shapes[name] = bool(re.search(r"^    pr: true\s*$", block, re.M))
doc_rows = {}
for m in re.finditer(r"^\| (Gm[A-Za-z.]+) \|(.*)\|\s*$", gm_doc, re.M):
    doc_rows[m.group(1)] = "PR" in m.group(2).rsplit("|", 1)[-1]
for shape, pr in shapes.items():
    if shape not in doc_rows:
        fail.append(f"shape {shape} (gm-shapes.yml) has no row in docs/strategy/golden-manifests-v1.md §6")
    elif doc_rows[shape] != pr:
        fail.append(f"shape {shape}: gm-shapes.yml says pr={pr}, the doc's Runs column says {'PR' if doc_rows[shape] else 'nightly only'}")
for shape in doc_rows:
    if shape not in shapes:
        fail.append(f"docs/strategy/golden-manifests-v1.md §6 lists {shape}, which .github/gm-shapes.yml does not run")
if not any(shapes.values()):
    fail.append(".github/gm-shapes.yml marks no shape `pr: true` — the PR-time lane would run nothing")

# 4b. Every integration event a PACKAGE publishes is catalogued with its fields in the
#     events guide — the wire contract a consumer binds to may not be undocumented
#     (four of eleven were, found by the 2026-09-01 audit).
events_doc = read("docs", "guide", "integration-events.md")
event_record = re.compile(r"record\s+(Goldpath\w+)\s*\(([^)]*)\)\s*:\s*IIntegrationEvent")
for base, dirs, names in os.walk(os.path.join(root, "packages")):
    dirs[:] = [d for d in dirs if d not in {"bin", "obj"}]
    for name in names:
        if not name.endswith(".cs"):
            continue
        source = open(os.path.join(base, name), encoding="utf-8", errors="replace").read()
        for m in event_record.finditer(source):
            event = m.group(1)
            if f"`{event}`" not in events_doc:
                fail.append(f"integration event {event} ({name}) missing from docs/guide/integration-events.md")
                continue
            for field in [p.strip().split()[-1] for p in m.group(2).split(",") if p.strip()]:
                if field not in events_doc:
                    fail.append(f"integration event {event}: field {field} not named in docs/guide/integration-events.md")

# 5. Every script is referenced SOMEWHERE a reader can find it.
corpus = ""
for scope in ["README.md", "CLAUDE.md"]:
    corpus += read(scope)
for base, dirs, names in os.walk(os.path.join(root, "docs")):
    for n in names:
        if n.endswith(".md"):
            corpus += read(os.path.relpath(os.path.join(base, n), root))
for n in os.listdir(os.path.join(root, ".github", "workflows")):
    corpus += read(".github", "workflows", n)
corpus += "".join(read("scripts", n) for n in os.listdir(os.path.join(root, "scripts")))
for script in sorted(os.listdir(os.path.join(root, "scripts"))):
    if script.endswith((".sh", ".py")) and script not in corpus.replace("docs-freshness.sh", script, 0):
        others = corpus
        if script not in others:
            fail.append(f"scripts/{script} is referenced nowhere (README, CLAUDE.md, docs, workflows, other scripts)")

# 6. Every template is in templates/README.md.
templates_doc = read("templates", "README.md")
for template in sorted(d for d in os.listdir(os.path.join(root, "templates"))
                       if d.startswith("goldpath-") and os.path.isdir(os.path.join(root, "templates", d))):
    if template not in templates_doc:
        fail.append(f"template {template} missing from templates/README.md")

# 7. The mutation ledgers agree on HOW MANY packages the hosted matrix scores. Three places
#    said ten, thirteen and fifteen at once (preview.8 coverage audit, 2026-09-05): the
#    nightly's own comment, the release checklist's parenthetical, and the matrix itself.
WORDS = {10: "ten", 11: "eleven", 12: "twelve", 13: "thirteen", 14: "fourteen", 15: "fifteen",
         16: "sixteen", 17: "seventeen", 18: "eighteen", 19: "nineteen", 20: "twenty",
         21: "twenty-one", 22: "twenty-two", 23: "twenty-three", 24: "twenty-four", 25: "twenty-five"}
nightly_text = read(".github", "workflows", "nightly.yml")
matrix = re.search(r"package: \[(.*?)\]", nightly_text, re.S)
if matrix:
    scored = [p.strip() for p in matrix.group(1).split(",") if p.strip()]
    spelled = WORDS.get(len(scored))
    if spelled is None:
        fail.append(f"mutation matrix has {len(scored)} packages — teach docs-freshness that number word")
    else:
        if f"hosted-fit {spelled}" not in nightly_text:
            fail.append(f"nightly.yml scores {len(scored)} packages but its comment does not say 'hosted-fit {spelled}'")
        checklist = read("docs", "ops", "release-checklist.md")
        if f"{spelled} packages" not in checklist:
            fail.append(f"the mutation matrix scores {len(scored)} packages; release-checklist.md does not say '{spelled} packages'")
else:
    fail.append("nightly.yml has no mutation package matrix — docs-freshness cannot check the count")

# 8. Every stryker exclusion carries a row in the exclusion ledger (stryker/README.md's own
#    rule: "An exclusion without a row below is a finding"). Nine were unrowed until 2026-09-05.
stryker_doc = read("stryker", "README.md")
for config in sorted(n for n in os.listdir(os.path.join(root, "stryker")) if n.endswith(".json")):
    package = config[:-5].replace("Goldpath.", "")
    for line in read("stryker", config).splitlines():
        line = line.strip().strip(",").strip('"')
        if not line.startswith("!"):
            continue
        excluded = line.rsplit("/", 1)[-1]
        if f"`{excluded}`" not in stryker_doc:
            fail.append(f"stryker/{config} excludes {excluded} with no row in stryker/README.md")

# 9. Every stryker config's test-projects resolve from the PACKAGE directory (the gate runs
#    Stryker there, because at the root Goldpath.sln switches it to solution mode, which ignores
#    test-projects), and a test project other than the package's own carries a ledger row —
#    borrowed tests raise a score, so the reason they count must be written down (2026-10-20).
import json
for config in sorted(n for n in os.listdir(os.path.join(root, "stryker")) if n.endswith(".json")):
    c = json.loads(read("stryker", config))["stryker-config"]
    package = config[:-5]
    homes = [d for d in ("packages", "analyzers", "tools")
             if os.path.isfile(os.path.join(root, d, package, c["project"]))]
    if len(homes) != 1:
        fail.append(f"stryker/{config}: project {c['project']} is not under packages/, analyzers/ or tools/")
        continue
    home = os.path.join(root, homes[0], package)
    for test_project in c.get("test-projects", []):
        if not os.path.isfile(os.path.normpath(os.path.join(home, test_project))):
            fail.append(f"stryker/{config}: test project {test_project} does not exist relative to {homes[0]}/{package}")
            continue
        borrowed = os.path.basename(test_project)[:-len(".csproj")]
        if borrowed != f"{package}.Tests" and not any(
                f"| {package[len('Goldpath.'):]} | `{borrowed}`" in line for line in stryker_doc.splitlines()):
            fail.append(f"stryker/{config} scores with {borrowed} but stryker/README.md has no row saying why")

if fail:
    print("── inventory sync: the docs stopped telling the truth:")
    for f in fail:
        print(f"  {f}")
    sys.exit(1)
print(f"── inventory sync: {len(packages)} packages, {len(verbs)} CLI verbs, golden-manifest shapes (and their PR subset), scripts and templates all documented")
PY
STATUS=$(( STATUS + $? ))
exit $(( STATUS > 0 ? 1 : 0 ))
