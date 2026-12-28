#!/usr/bin/env python3
"""Names the Nino skills (and the directory AGENTS.md) a task needs, so they load even when the model would not have
picked them from their descriptions alone.

- UserPromptSubmit: the skills whose "Triggers:" list (at the end of each SKILL.md's description) or
  `metadata.triggers` (more words of the same kind, for this hook alone: a description may have 1,024 characters)
  matches the prompt, most matches first. A word or phrase matches whole words, a path or symbol (any other ASCII
  character) anywhere, a word ending in "*" as a prefix ("NINO0*" for every rule id), Chinese anywhere.
- PreToolUse: before the first edit of a file in an area, the skills that govern it and the nearest AGENTS.md;
  before a command of COMMANDS, the skill that governs it.

`skill-hint.py --brief FILE` prints the same for a task written for another agent.

Each skill or file is named once per session. Reads the hook's JSON on stdin; prints nothing when there is nothing new
to say, and never blocks."""
import glob, json, os, re, sys, tempfile

OTHER_RUNTIME = ["audit-runtimes", "optimize-runtimes", "audit-security", "feature"]
AREAS = [  # (path prefix, skills), most specific first; every match applies
    ("runtimes/csharp/src/Nino.Generator/Analysis/", ["audit-analyzer"]),
    ("runtimes/csharp/src/Nino.Generator.CodeFixes/", ["audit-analyzer"]),
    ("runtimes/csharp/src/Nino.Generator/Generation/Emit/", ["audit-generated-code", "optimize"]),
    ("runtimes/csharp/src/Nino.Generator", ["audit-generator", "feature"]),
    ("runtimes/csharp/src/Nino.Codegen", ["audit-runtimes", "audit-generated-code", "optimize-runtimes"]),
    ("runtimes/csharp/src/Nino.Core/Attributes/", ["audit-naming", "audit-docs"]),
    ("runtimes/csharp/src/Nino.Core/Internal/Collections/", ["storage-layer"]),
    ("runtimes/csharp/src/Nino.Core/Internal/Blocks/", ["storage-layer"]),
    ("runtimes/csharp/src/Nino.Core/Formatters/Collections/", ["storage-layer"]),
    ("runtimes/csharp/src/Nino.Core/", ["audit-core", "optimize", "audit-security", "feature"]),
    ("runtimes/csharp/src/Nino.Immutable/", ["storage-layer", "audit-core", "runtime-internals", "optimize", "feature"]),
    ("runtimes/csharp/src/Nino.AspNetCore/", ["audit-core", "feature"]),
    ("runtimes/csharp/src/Nino.UnityTypes/", ["audit-core", "platforms"]),
    ("runtimes/csharp/src/Nino.Unity/", ["platforms", "audit-code"]),
    ("runtimes/go/bench", ["benchmark-cases", "benchmark"]),
    ("runtimes/rust/bench", ["benchmark-cases", "benchmark"]),
    ("runtimes/typescript/bench", ["benchmark-cases", "benchmark"]),
    ("runtimes/go/", OTHER_RUNTIME),
    ("runtimes/rust/", OTHER_RUNTIME),
    ("runtimes/typescript/", OTHER_RUNTIME),
    ("tests/conformance/", ["wire-format", "audit-security"]),
    ("docs/spec/", ["wire-format"]),
    ("runtimes/csharp/tests/Nino.RuntimeTests/", ["runtime-internals", "platforms"]),
    ("runtimes/csharp/tests/Nino.Fuzz/", ["audit-security"]),
    ("runtimes/csharp/tests/", ["feature"]),
    ("runtimes/csharp/benchmarks/Nino.Benchmark/", ["benchmark-cases"]),
    ("runtimes/csharp/benchmarks/", ["benchmark", "audit-code"]),
    ("runtimes/csharp/tools/BenchGen/", ["benchmark-cases"]),
    (".github/ab-request.txt", ["benchmark"]),
    (".github/dotnet-ab-request.txt", ["benchmark"]),
    (".github/", ["audit-ci"]),
    ("runtimes/csharp/Directory.Packages.props", ["audit-ci"]),
    ("runtimes/csharp/tools/", ["audit-code"]),
    ("tools/", ["audit-code"]),
    ("skills/", ["audit-docs"]),
    ("docs/", ["audit-docs"]),
    ("README", ["audit-docs"]),
    (".github/CONTRIBUTING.md", ["audit-docs"]),
    (".claude/", ["audit-layout"]),
    ("AGENTS.md", ["audit-layout"]),
]
COMMANDS = [  # (a part of a shell command, skills)
    ("git commit", ["verify"]),
    ("git push", ["verify"]),
    ("gh pr create", ["verify"]),
    ("gh pr merge", ["verify"]),
    ("git branch -d", ["housekeeping"]),
    ("git branch -D", ["housekeeping"]),
    ("git worktree remove", ["housekeeping"]),
    ("push origin --delete", ["housekeeping"]),
    ("gh issue create", ["track-work"]),
    ("gh issue close", ["track-work"]),
    ("/issues -f title", ["track-work"]),
    ("/milestones", ["track-work"]),
]
MAX_PROMPT_SKILLS = 4
LATER = "later:"


def triggers(root):
    """{skill: [trigger words]} from the "Triggers:" sentence of every skill's description."""
    found = {}
    for path in glob.glob(os.path.join(root, ".claude/skills/*/SKILL.md")) + glob.glob(os.path.join(root, "skills/*/SKILL.md")):
        try:
            text = open(path, encoding="utf-8").read()
        except OSError:
            continue
        m = re.search(r"^description:\s*\"?(.*?)\"?\s*$", text, re.M)
        if not m or "Triggers:" not in m.group(1):
            continue
        words = m.group(1).split("Triggers:", 1)[1].rstrip(". ")
        more = re.search(r"^  triggers: \"(.*)\"$", text, re.M)
        if more:
            words += ", " + more.group(1)
        found[os.path.basename(os.path.dirname(path))] = [w.strip().strip('"').lstrip("*") for w in words.split(",") if w.strip()]
    return found


def matches(word, prompt):
    if not word:
        return False
    if not word.isascii():
        return word.lower() in prompt.lower()
    if word.endswith("*"):  # a prefix: "NINO0*" matches NINO029
        return re.search(r"(?<![A-Za-z0-9_])" + re.escape(word[:-1].lower()), prompt.lower()) is not None
    if re.fullmatch(r"[A-Za-z][A-Za-z0-9 \-]*", word):  # a word or phrase: whole words only
        return re.search(r"(?<![A-Za-z0-9_])" + re.escape(word.lower()) + r"(?![A-Za-z0-9_])", prompt.lower()) is not None
    return word.lower() in prompt.lower()  # a path, file name or symbol


def prompt_skills(root, prompt, limit=MAX_PROMPT_SKILLS, least=1):
    scored = []
    for skill, words in triggers(root).items():
        hits = sum(1 for w in words if matches(w, prompt))
        if hits >= least:
            scored.append((-hits, skill))
    return [skill for _, skill in sorted(scored)[:limit]]


def tool_input(event):
    """The tool's input as a dict. An apply_patch call (Codex, Copilot with a GPT model) passes the patch as text, or
    under "input": the first file it names stands for the edit."""
    data = event.get("tool_input") or {}
    text = data if isinstance(data, str) else data.get("input") if isinstance(data, dict) else None
    if isinstance(text, str):
        file = re.search(r"^\*\*\* (?:Add|Update|Delete) File: (.+)$", text, re.M)
        return {"file_path": file.group(1).strip()} if file else {}
    return data if isinstance(data, dict) else {}


def edit_hints(root, data):
    path = data.get("file_path") or data.get("notebook_path") or data.get("path") or ""  # Copilot's edits say "path"
    rel = os.path.relpath(os.path.abspath(path), root) if path else ""
    if not rel or rel.startswith(".."):
        return [], None
    skills = []
    for prefix, names in AREAS:
        if rel.startswith(prefix) or os.path.basename(rel).startswith(prefix):
            skills += [n for n in names if n not in skills]
    d = os.path.dirname(rel)
    while d:
        if os.path.isfile(os.path.join(root, d, "AGENTS.md")):
            return skills, os.path.join(d, "AGENTS.md")
        d = os.path.dirname(d)
    return skills, None


def main():
    try:
        event = json.load(sys.stdin)
    except ValueError:
        return
    root = os.environ.get("CLAUDE_PROJECT_DIR") or event.get("cwd") or os.getcwd()
    name = event.get("hook_event_name", "PreToolUse")
    skills, agents = [], None
    if name == "UserPromptSubmit":
        skills = prompt_skills(root, event.get("prompt", ""))
    elif event.get("tool_name") == "Bash":
        command = tool_input(event).get("command", "")
        for part, names in COMMANDS:
            if part in command:
                skills += [n for n in names if n not in skills]
    else:
        skills, agents = edit_hints(root, tool_input(event))

    seen_file = os.path.join(tempfile.gettempdir(), f"nino-skill-hints-{event.get('session_id', 'none')}")
    try:
        seen = set(open(seen_file).read().split())
    except OSError:
        seen = set()
    if name == "UserPromptSubmit" and "COPILOT_PROJECT_DIR" in os.environ:
        # Copilot's CLI does not pass a prompt hook's words on to the model, but it does a tool hook's: keep them for
        # the session's next edit or command.
        with open(seen_file, "a") as f:
            f.write(" ".join(LATER + s for s in skills) + " ")
        return
    skills = [s[len(LATER):] for s in sorted(seen) if s.startswith(LATER)] + skills
    new = [s for s in dict.fromkeys(skills) if s not in seen]
    new_agents = agents if agents and agents not in seen else None
    if not new and not new_agents:
        return
    parts = []
    if new:
        parts.append("Load these Nino skills with the Skill tool before continuing, if not loaded yet: " + ", ".join(new) + ".")
    if new_agents:
        parts.append(f"Read {new_agents} in full first: the file map and local rules of this directory.")
    try:
        with open(seen_file, "a") as f:
            f.write(" ".join(new + ([new_agents] if new_agents else [])) + " ")
    except OSError:
        pass  # a sandbox without the temporary directory: named again next time
    print(json.dumps({"hookSpecificOutput": {"hookEventName": name, "additionalContext": " ".join(parts)}}))


def brief(path):
    """The skills and AGENTS.md files for a written task: those its words trigger and those of every path it names. For
    an agent that runs without this hook (Copilot's CLI in a folder that is not trusted skips a repository's hooks)."""
    root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    text = open(path, encoding="utf-8").read()
    skills, agents = [], []
    for name in re.findall(r"[\w.\-]+(?:/[\w.\-]+)+/?", text):
        if name.startswith((".claude/", ".agents/")):  # a skill to read, not a file to change
            continue
        for base in ("", "runtimes/csharp/", "runtimes/csharp/src/Nino.Core/", "runtimes/csharp/src/Nino.Generator/"):  # often left out
            if os.path.exists(os.path.join(root, base + name)):
                found, near = edit_hints(root, {"file_path": os.path.join(root, base + name)})
                skills += [s for s in found if s not in skills]
                agents += [near] if near and near not in agents else []
                break
    skills += [s for s in prompt_skills(root, text, limit=8, least=3) if s not in skills]
    print("Load these Nino skills before you start, with the skill tool or by reading .claude/skills/<name>/SKILL.md: "
          + ", ".join(skills) + ("." if skills else "none matched; choose from the table in AGENTS.md."))
    if agents:
        print("Read in full before changing files there: " + ", ".join(agents) + ".")


if __name__ == "__main__":
    brief(sys.argv[2]) if sys.argv[1:2] == ["--brief"] else main()
