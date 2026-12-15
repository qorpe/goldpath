#!/usr/bin/env bash
# GA gate G4 (docs/rfc/goldpath-ga-readiness.md §7.1, §8.1, the rc.1 row: "From here PublicAPI is
# additions-only"). The .NET half of the freeze; scripts/surface-freeze-gate.sh is the non-.NET half.
#
# PublicApiAnalyzers (RS0016/RS0017) only keep the ledgers in step with the code: deleting a member
# together with its PublicAPI.Shipped.txt line, or recording a `*REMOVED*` line that roll-shipped.sh
# then deletes on the train, is legal for the analyzer. This gate is the ratchet that makes it not.
#
# One committed baseline, scripts/api-freeze-gate.baseline.txt: a `# floor: N` header and one
# `path | line` per frozen Shipped line. It may only GROW. Once armed, the gate fails on
#   - a baseline line missing from its package's PublicAPI.Shipped.txt (a removal or a signature
#     change: a rename is a removal plus an addition), the Shipped file itself gone included;
#   - a `*REMOVED*` line in a PublicAPI.Unshipped.txt naming a baseline line of its sibling Shipped file;
#   - a baseline holding fewer lines than its floor, a line held twice or a line not in `path | line`
#     form;
#   - a baseline path that is not one of the ledgers the gate itself enumerates: a PublicAPI.Shipped.txt
#     under packages/, outside bin/obj, with a *.csproj beside it, spelled in its own normal form (no
#     `..`, `.` or empty segment, no backslash, no surrounding space). A copied ledger is not a ledger,
#     so a line cannot be re-pointed at a copy and then deleted from the real one. It is an allow-list:
#     whatever spelling or location is not a real package's ledger is refused, named or not.
# What ONE tree cannot tell from a smaller or different baseline — a floor lowered together with the
# lines it held, or a line re-pointed at another real package's ledger (a whole package copied, its
# project included) — needs the base branch's baseline compared `path | line` verbatim: #401 Part 2/2
# (open-threads T83).
# Lines are compared after stripping ONE optional leading `[ID]` prefix on both sides — the same
# strip as scripts/api-review-gate.sh — so marking a member experimental is not a removal.
#
# Unarmed (no baseline line and no floor) it says so and exits 0. Arming is the 1.0.0-rc.1 release
# PR's job (docs/ops/release-checklist.md): after the roll, `--arm` writes every Shipped line and
# sets the floor. NOT yet here (#401, Part 2/2): the experimental exemption for Goldpath.Approvals and
# Goldpath.FileExchange, and the CI wiring.
#
# Modes:
#   (default)                compare the tree with the baseline
#   --arm                    write the baseline from every PublicAPI.Shipped.txt; refused if armed
#   --refuse-removals        roll-shipped.sh, before it touches a ledger: red on a *REMOVED* line
#                            naming a baseline line (no-op unarmed)
#   --extend FILE            roll-shipped.sh, after the roll: append FILE's `path | line` additions
#                            and raise the floor to the new count (no-op unarmed)
#   --selftest               plant each fault in a scratch copy: red for each, green unplanted
set -euo pipefail
cd "$(dirname "$0")/.."
python3 - "$@" <<'PY'
import os, posixpath, re, shutil, subprocess, sys, tempfile

BASELINE = "scripts/api-freeze-gate.baseline.txt"
FLOOR = re.compile(r"^# floor: (\d+)$")
PREFIX = re.compile(r"^\[[A-Za-z0-9_]+\]")   # scripts/api-review-gate.sh's strip, exactly
REMOVED = "*REMOVED*"
SKIP_DIRS = {".git", "bin", "obj", "node_modules"}
HEADER = """# GA gate G4: the frozen PublicAPI.Shipped.txt lines, `path | line`. It may only grow:
# scripts/roll-shipped.sh appends a train's additions and raises the floor. Never edit by hand.
"""


def bare(line):
    """One leading `[ID]` prefix stripped (an experimental member's mark under PublicApiAnalyzers 5.x)."""
    return PREFIX.sub("", line, count=1)


def ledger_files(root, name):
    for base, dirs, names in os.walk(os.path.join(root, "packages")):
        dirs[:] = sorted(d for d in dirs if d not in SKIP_DIRS)
        if name in names:
            yield os.path.relpath(os.path.join(base, name), root).replace(os.sep, "/")


def shipped_files(root):
    return ledger_files(root, "PublicAPI.Shipped.txt")


def is_package_ledger(root, path):
    """A real package's Shipped ledger: a *.csproj beside it."""
    return any(name.endswith(".csproj") for name in os.listdir(os.path.dirname(os.path.join(root, path))))


def ledgers(root):
    """The only paths a baseline line may name: the Shipped ledgers the gate enumerates, each a real package's."""
    return {path for path in shipped_files(root) if is_package_ledger(root, path)}


def normal_path(path):
    """True when `path` is spelled in its own normal form: the same text as its normpath, segment by segment."""
    segments = path.split("/")
    return (path == path.strip() and "\\" not in path and posixpath.normpath(path) == path
            and not any(segment in ("", ".", "..") for segment in segments))


def ledger(root, path):
    """A ledger's entries: every line but the `#nullable` header and blank lines."""
    full = os.path.join(root, path)
    if not os.path.exists(full):
        return None
    with open(full, encoding="utf-8") as f:
        return [raw.rstrip("\n") for raw in f if raw.strip() and not raw.startswith("#nullable")]


def read_baseline(root):
    """(floor, entries, problems). A missing baseline file is unarmed; anything malformed is a problem."""
    full = os.path.join(root, BASELINE)
    floor, entries, problems = 0, [], []
    if not os.path.exists(full):
        return floor, entries, [f"{BASELINE} is missing"]
    with open(full, encoding="utf-8") as f:
        for number, raw in enumerate(f, 1):
            line = raw.rstrip("\n")
            if m := FLOOR.match(line):
                floor = int(m.group(1))
                continue
            if not line.strip() or line.startswith("#"):
                continue
            path, sep, entry = line.partition(" | ")
            if not sep or not entry or not normal_path(path) or not path.startswith("packages/") \
                    or not path.endswith("/PublicAPI.Shipped.txt"):
                problems.append(f"{BASELINE}:{number} is not `packages/…/PublicAPI.Shipped.txt | line`, "
                                f"its path in normal form: {line}")
                continue
            entries.append((path, entry))
    return floor, entries, problems


def armed(floor, entries):
    return floor > 0 or bool(entries)


def removal_findings(root, entries):
    """Every *REMOVED* line in an Unshipped ledger that names a baseline line of its sibling Shipped ledger."""
    frozen = {}
    for path, entry in entries:
        frozen.setdefault(path, set()).add(bare(entry))
    findings = []
    for path in sorted(frozen):
        unshipped = path[: -len("Shipped.txt")] + "Unshipped.txt"
        for number, line in enumerate(ledger(root, unshipped) or [], 1):
            if line.startswith(REMOVED) and bare(line[len(REMOVED):]) in frozen[path]:
                findings.append(f"{unshipped} retires a frozen line ({REMOVED}): {line[len(REMOVED):]}")
    return findings


def check(root):
    """Returns (armed, findings); no findings means green."""
    floor, entries, findings = read_baseline(root)
    if not armed(floor, entries) and not findings:
        return False, []
    if len(entries) < floor:
        findings.append(f"the baseline holds {len(entries)} lines; its floor is {floor}, and it may only grow")
    seen = set()
    for path, entry in entries:
        if (path, bare(entry)) in seen:
            findings.append(f"the baseline holds a line twice ({path}): {entry}")
        seen.add((path, bare(entry)))

    known = ledgers(root)
    shipped = {}
    for path, entry in entries:
        if path not in shipped:
            lines = ledger(root, path) if path in known else None
            shipped[path] = None if lines is None else {bare(line) for line in lines}
        if shipped[path] is None and os.path.lexists(os.path.join(root, path)):
            findings.append(f"{path} is not a package's PublicAPI.Shipped.txt (no project beside it, or outside "
                            f"the ledgers the gate enumerates): a baseline line cannot be re-pointed: {entry}")
        elif shipped[path] is None:
            findings.append(f"{path} is gone, and the baseline freezes its lines: {entry}")
        elif bare(entry) not in shipped[path]:
            findings.append(f"{path} no longer ships a frozen line (removed, or its signature changed): {entry}")
    findings.extend(removal_findings(root, entries))
    return True, findings


def report(root):
    is_armed, findings = check(root)
    if not is_armed:
        print("api-freeze-gate: not armed — arms in the 1.0.0-rc.1 release PR")
        return 0
    if findings:
        print("api-freeze-gate: a frozen public signature left the surface (GA gate G4, additions-only from rc.1):")
        for finding in findings:
            print(f"  - {finding}")
        print("From 1.0.0-rc.1 PublicAPI is additions-only (versioning D2: a removal is a major version).")
        print("Keep the member, or add its replacement beside it and leave the old one shipped.")
        return 1
    floor, entries, _ = read_baseline(root)
    print(f"api-freeze-gate: every frozen line ships; {len(entries)} baseline line(s), floor {floor}.")
    return 0


def write_baseline(root, entries, floor=None):
    with open(os.path.join(root, BASELINE), "w", encoding="utf-8") as f:
        f.write(HEADER)
        f.write(f"# floor: {len(entries) if floor is None else floor}\n")
        for path, entry in entries:
            f.write(f"{path} | {entry}\n")


def arm(root):
    floor, entries, problems = read_baseline(root)
    if problems or armed(floor, entries):
        print("api-freeze-gate: refusing to arm — the baseline is already armed (or malformed); it may only grow")
        return 1
    pending = [path for path in ledger_files(root, "PublicAPI.Unshipped.txt") if ledger(root, path)]
    if pending:
        # Armed before the roll, the freeze would hold lines this train retires and miss what it adds.
        print("api-freeze-gate: refusing to arm — run scripts/roll-shipped.sh first; pending entries in:",
              *pending, sep="\n  - ")
        return 1
    known = ledgers(root)
    strays = [path for path in shipped_files(root) if path not in known]
    if strays:
        print("api-freeze-gate: refusing to arm — a PublicAPI.Shipped.txt with no project beside it:",
              *strays, sep="\n  - ")
        return 1
    fresh = [(path, line) for path in shipped_files(root) for line in ledger(root, path)]
    write_baseline(root, fresh)
    print(f"api-freeze-gate: armed with {len(fresh)} line(s) from every PublicAPI.Shipped.txt; floor {len(fresh)}.")
    return 0


def refuse_removals(root):
    floor, entries, problems = read_baseline(root)
    if problems:
        print("api-freeze-gate: the baseline is malformed:", *problems, sep="\n  - ")
        return 1
    if not armed(floor, entries):
        return 0
    findings = removal_findings(root, entries)
    if findings:
        print("api-freeze-gate: the roll would retire frozen lines (GA gate G4):", *findings, sep="\n  - ")
        return 1
    return 0


def extend(root, additions_file):
    floor, entries, problems = read_baseline(root)
    if problems:
        print("api-freeze-gate: the baseline is malformed:", *problems, sep="\n  - ")
        return 1
    if not armed(floor, entries):
        return 0
    with open(additions_file, encoding="utf-8") as f:
        additions = [tuple(raw.rstrip("\n").split(" | ", 1)) for raw in f if raw.strip()]
    known = ledgers(root)
    strays = [" | ".join(addition) for addition in additions if len(addition) != 2 or not addition[1]
              or addition[0] not in known]
    if strays:
        # Refused before the baseline is written: a frozen line may only name a real package's ledger.
        print("api-freeze-gate: refusing to freeze additions that name no package's PublicAPI.Shipped.txt:",
              *strays, sep="\n  - ")
        return 1
    present = {(path, bare(entry)) for path, entry in entries}
    added = [(path, entry) for path, entry in additions if (path, bare(entry)) not in present]
    # The floor rises by what was added and never falls: a baseline already short of it stays red.
    new_floor = max(floor, len(entries)) + len(added)
    write_baseline(root, entries + added, new_floor)
    print(f"api-freeze-gate: {len(added)} addition(s) frozen; floor {new_floor}.")
    return 0


def selftest():
    """Arms a scratch copy from the real ledgers and plants each fault: red for each, green unplanted."""
    def roll(root):
        return subprocess.run(["bash", "scripts/roll-shipped.sh"], cwd=root, capture_output=True, text=True)

    def scratch(arm_it=True):
        tmp = tempfile.mkdtemp(prefix="api-freeze-gate-")
        for base, dirs, names in os.walk("packages"):
            dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
            for name in names:
                if name in ("PublicAPI.Shipped.txt", "PublicAPI.Unshipped.txt") or name.endswith(".csproj"):
                    os.makedirs(os.path.join(tmp, base), exist_ok=True)
                    shutil.copy(os.path.join(base, name), os.path.join(tmp, base, name))
        os.makedirs(os.path.join(tmp, "scripts"))
        for script in ("scripts/api-freeze-gate.sh", "scripts/roll-shipped.sh"):
            shutil.copy(script, os.path.join(tmp, script))
        write_baseline(tmp, [])
        if arm_it:
            # As the release checklist does it: the train's roll, then the arming.
            rolled = roll(tmp)
            armed_now = subprocess.run(["bash", "scripts/api-freeze-gate.sh", "--arm"], cwd=tmp, capture_output=True, text=True)
            if rolled.returncode != 0 or armed_now.returncode != 0:
                raise SystemExit(f"api-freeze-gate selftest: could not arm a scratch copy: {rolled.stdout}{rolled.stderr}"
                                 f"{armed_now.stdout}{armed_now.stderr}")
        return tmp

    def first_frozen(root):
        return read_baseline(root)[1][0]

    def rewrite(root, path, change):
        full = os.path.join(root, path)
        with open(full, encoding="utf-8") as f:
            lines = f.read().split("\n")
        with open(full, "w", encoding="utf-8") as f:
            f.write("\n".join(change(lines)))

    def append(root, path, line):
        with open(os.path.join(root, path), "a", encoding="utf-8") as f:
            f.write(line + "\n")

    def delete_shipped_line(root):
        path, entry = first_frozen(root)
        rewrite(root, path, lambda lines: [l for l in lines if l != entry])

    def change_signature(root):
        path, entry = first_frozen(root)
        rewrite(root, path, lambda lines: [l + "!" if l == entry else l for l in lines])

    def unshipped_of(path):
        return path[: -len("Shipped.txt")] + "Unshipped.txt"

    def removed_marker(root, prefix=""):
        path, entry = first_frozen(root)
        append(root, unshipped_of(path), REMOVED + prefix + bare(entry))

    def shorten_baseline(root):
        floor, entries, _ = read_baseline(root)
        rewrite(root, BASELINE, lambda lines: [l for l in lines if l != f"{entries[-1][0]} | {entries[-1][1]}"])

    def swap_for_duplicate(root):
        floor, entries, _ = read_baseline(root)
        last = f"{entries[-1][0]} | {entries[-1][1]}"
        first = f"{entries[0][0]} | {entries[0][1]}"
        rewrite(root, BASELINE, lambda lines: [first if l == last else l for l in lines])

    def delete_shipped_file(root):
        os.remove(os.path.join(root, first_frozen(root)[0]))

    def malformed_line(root):
        append(root, BASELINE, "not a baseline line")

    def repoint(target):
        """Copies the first frozen line's ledger to `target`, re-points that baseline line at the copy, and deletes
        the line from the real ledger: the floor and the count kept, so only the path rule can see it."""
        def plant(root):
            path, entry = first_frozen(root)
            copy = os.path.normpath(os.path.join(root, target(path)))
            os.makedirs(os.path.dirname(copy), exist_ok=True)
            shutil.copy(os.path.join(root, path), copy)
            original = f"{path} | {entry}"
            moved = f"{target(path)} | {entry}"
            rewrite(root, BASELINE, lambda lines: [moved if l == original else l for l in lines])
            rewrite(root, path, lambda lines: [l for l in lines if l != entry])
        return plant

    planted = [
        ("a deleted Shipped line", delete_shipped_line),
        ("a changed signature", change_signature),
        ("a *REMOVED* line naming a baseline line", removed_marker),
        ("a *REMOVED* line naming a baseline line under an [ID] prefix", lambda r: removed_marker(r, "[GPEXP999]")),
        ("a baseline shortened below its floor", shorten_baseline),
        ("a baseline line swapped for a duplicate, the count kept", swap_for_duplicate),
        ("a package's PublicAPI.Shipped.txt gone", delete_shipped_file),
        ("a malformed baseline line", malformed_line),
        ("a baseline line re-pointed through `..` to a copied ledger, the real line deleted",
         repoint(lambda path: "packages/../decoy/PublicAPI.Shipped.txt")),
        ("a baseline line re-pointed to a copied ledger in a package with no project, the real line deleted",
         repoint(lambda path: "packages/Decoy/PublicAPI.Shipped.txt")),
        ("a baseline line re-pointed to a copied ledger under a package's obj/, the real line deleted",
         repoint(lambda path: posixpath.dirname(path) + "/obj/PublicAPI.Shipped.txt")),
        ("a baseline line re-pointed through a `./` segment to a copied ledger, the real line deleted",
         repoint(lambda path: "packages/./Decoy/PublicAPI.Shipped.txt")),
    ]

    failures = []
    if read_baseline(".")[2]:
        failures.append(f"the committed baseline is malformed: {read_baseline('.')[2]}")

    def expect(name, root, red):
        is_armed, findings = check(root)
        if red and not findings:
            failures.append(f"planted fault NOT caught: {name}")
        elif not red and findings:
            failures.append(f"{name} went red: {findings}")
        elif red:
            print(f"api-freeze-gate selftest: red as it should be — {name}")
        return is_armed

    clean = scratch()
    if not expect("the unplanted armed copy", clean, red=False):
        failures.append("arming the scratch copy left it unarmed")

    added = scratch()
    path, _ = first_frozen(added)
    append(added, path, "Goldpath.Selftest.Added() -> void")
    expect("an added Shipped line", added, red=False)

    experimental = scratch()
    path, entry = first_frozen(experimental)
    rewrite(experimental, path, lambda lines: ["[GPEXP999]" + l if l == entry else l for l in lines])
    expect("a frozen line marked with an [ID] prefix", experimental, red=False)

    early = scratch(arm_it=False)
    path = next(shipped_files(early))
    append(early, path[: -len("Shipped.txt")] + "Unshipped.txt", "Goldpath.Selftest.Pending() -> void")
    early_arm = subprocess.run(["bash", "scripts/api-freeze-gate.sh", "--arm"], cwd=early, capture_output=True, text=True)
    if early_arm.returncode == 0 or armed(*read_baseline(early)[:2]):
        failures.append(f"arming before the roll was not refused: {early_arm.stdout}")
    else:
        print("api-freeze-gate selftest: red as it should be — arming before the roll")
    rearm = subprocess.run(["bash", "scripts/api-freeze-gate.sh", "--arm"], cwd=clean, capture_output=True, text=True)
    if rearm.returncode == 0:
        failures.append("re-arming an armed baseline was not refused")
    else:
        print("api-freeze-gate selftest: red as it should be — re-arming an armed baseline")
    shutil.rmtree(early)

    for name, plant in planted:
        root = scratch()
        plant(root)
        expect(name, root, red=True)
        shutil.rmtree(root)

    # The roll, armed: it refuses to retire a frozen line and leaves every ledger untouched.
    refused = scratch()
    path, entry = first_frozen(refused)
    append(refused, unshipped_of(path), REMOVED + entry)
    before = open(os.path.join(refused, path), encoding="utf-8").read()
    result = roll(refused)
    if result.returncode == 0 or open(os.path.join(refused, path), encoding="utf-8").read() != before:
        failures.append(f"the armed roll retired a frozen line: {result.stdout}{result.stderr}")
    else:
        print("api-freeze-gate selftest: red as it should be — the armed roll retiring a frozen line")

    # The roll, armed: it freezes the train's additions and raises the floor.
    grows = scratch()
    floor_before = read_baseline(grows)[0]
    path, _ = first_frozen(grows)
    append(grows, unshipped_of(path), "Goldpath.Selftest.Rolled() -> void")
    result = roll(grows)
    floor_after, entries_after, _ = read_baseline(grows)
    if result.returncode != 0 or floor_after != floor_before + 1 \
            or (path, "Goldpath.Selftest.Rolled() -> void") not in entries_after or check(grows)[1]:
        failures.append(f"the armed roll did not freeze its addition (floor {floor_before} -> {floor_after}): "
                        f"{result.stdout}{result.stderr}")

    # Arming refuses a Shipped ledger with no project beside it rather than freezing a copy.
    stray = scratch(arm_it=False)
    if roll(stray).returncode != 0:
        failures.append("the unarmed roll of the stray-ledger copy failed")
    os.makedirs(os.path.join(stray, "packages", "Decoy"))
    shutil.copy(os.path.join(stray, next(shipped_files(stray))), os.path.join(stray, "packages", "Decoy", "PublicAPI.Shipped.txt"))
    stray_arm = subprocess.run(["bash", "scripts/api-freeze-gate.sh", "--arm"], cwd=stray, capture_output=True, text=True)
    if stray_arm.returncode == 0 or armed(*read_baseline(stray)[:2]) or "no project beside it" not in stray_arm.stdout:
        failures.append(f"arming over a ledger with no project beside it was not refused: {stray_arm.stdout}")
    else:
        print("api-freeze-gate selftest: red as it should be — arming over a ledger with no project beside it")

    # --extend refuses an addition naming no package's ledger, and leaves the baseline as it was.
    extended = scratch()
    before = open(os.path.join(extended, BASELINE), encoding="utf-8").read()
    additions = os.path.join(extended, "additions.txt")
    with open(additions, "w", encoding="utf-8") as f:
        f.write("packages/../decoy/PublicAPI.Shipped.txt | Goldpath.Selftest.Stray() -> void\n")
    result = subprocess.run(["bash", "scripts/api-freeze-gate.sh", "--extend", additions], cwd=extended,
                            capture_output=True, text=True)
    if result.returncode == 0 or open(os.path.join(extended, BASELINE), encoding="utf-8").read() != before:
        failures.append(f"--extend froze an addition naming no package's ledger: {result.stdout}")
    else:
        print("api-freeze-gate selftest: red as it should be — --extend with an addition naming no package's ledger")

    # The roll, unarmed: exactly as before — a removal is applied and nothing is frozen.
    unarmed = scratch(arm_it=False)
    path = next(shipped_files(unarmed))
    entry = ledger(unarmed, path)[0]
    append(unarmed, unshipped_of(path), REMOVED + entry)
    result = roll(unarmed)
    if result.returncode != 0 or entry in ledger(unarmed, path) or armed(*read_baseline(unarmed)[:2]) \
            or check(unarmed) != (False, []):
        failures.append(f"the unarmed roll did not behave as before: {result.stdout}{result.stderr}")

    for root in (clean, added, experimental, refused, grows, unarmed, stray, extended):
        shutil.rmtree(root)
    if failures:
        print("api-freeze-gate selftest FAILED:")
        for failure in failures:
            print(f"  - {failure}")
        return 1
    print("api-freeze-gate selftest: green unplanted, on an addition and on an [ID] mark; every planted fault red;"
          " the armed roll refuses a frozen removal and freezes its additions; the unarmed roll is unchanged.")
    return 0


args = sys.argv[1:]
if args == ["--selftest"]:
    sys.exit(selftest())
if args == ["--arm"]:
    sys.exit(arm("."))
if args == ["--refuse-removals"]:
    sys.exit(refuse_removals("."))
if len(args) == 2 and args[0] == "--extend":
    sys.exit(extend(".", args[1]))
if args:
    print(f"api-freeze-gate: unknown arguments {args} (see the header for the modes)")
    sys.exit(2)
sys.exit(report("."))
PY
