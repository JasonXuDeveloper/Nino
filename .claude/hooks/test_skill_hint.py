"""The prompt hook (skill-hint.py) names the right skill: the owner's own words, real paths and commands. When a prompt
should have loaded a skill and did not, add it here with the trigger that fixes it.

python3 -m unittest discover -s .claude/hooks -p 'test_*.py'"""
import json, os, re, subprocess, sys, tempfile, unittest, uuid

HOOKS = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HOOKS))

PROMPTS = {  # what the owner wrote: a skill that has to be among those named
    "继续优化性能吧，而且我看你读怎么会这么慢": "optimize",
    "看看还能怎么简化和统一化，然后优化一下": "audit-redundancy",
    "慢的或持平的继续研究能否进一步优化，记得要dry、统一、共用、通用、解耦这些": "audit-code",
    "慢的或持平的继续研究能否进一步优化": "optimize",
    "有没有更快的做法？Luminpack是怎么做的？你研究一下": "audit-perf",
    "为什么我们快速建表不用而用逐个添加": "storage-layer",
    "比如树结构的读写之类的看看批量做了没": "storage-layer",
    "看看统一去重、抽象之类的做了吗": "storage-layer",
    "你数组拷贝，如果 T 是非托管类型，那不应该一次性批量直接拷贝吗": "storage-layer",
    "这个集合怎么还在逐个添加": "storage-layer",
    "尽可能的不要维护多套逻辑，除非某个东西在另一个平台有很大收益": "audit-code",
    "怎么还有几十上百个不同的专用循环？不应该每个类型都单独写一个吧": "audit-redundancy",
    "不要因为变慢了就回退原路径，不要留两条路径": "optimize",
    "用户自己的集合可以走批量啊，你用标签标识一下": "feature",
    "还要看看prefetch做了没有": "optimize",
    "可以针对cpu型号做不同做法": "platforms",
    "多态优化了没有": "optimize",
    "字典读写怎么这么慢": "optimize",
    "Write values of a known size straight into a foreign IBufferWriter": "optimize",
    "inlinearray和fixed为啥不能通过标签识别呢": "audit-core",
    "go rust ts为啥要拒绝": "audit-runtimes",
    "现在大概会生成什么样的代码？这个代码通用吗": "audit-generated-code",
    "看看我们的 benchmark 有没有漏掉什么用例，把常用的都覆盖上": "benchmark-cases",
    "记得同步到文档之类的": "audit-docs",
    "maple咋改呢": "audit-ci",
    "dependabot的pr可能需要合并了": "audit-ci",
    "能合并的 PR 你自己合": "verify",
    "617的问题加到unit test了吗，是什么导致的，怎么修呢": "debug",
    "为什么还会慢？为什么路径还会错？没看明白": "debug",
    "the conformance job crashes with SIGBUS on arm64": "debug",
    "205 tests failed on net8.0: Unable to load the service index for source https://api.nuget.org": "debug",
    "three Rust cases of cargo bench got slower on the runners": "optimize-runtimes",
    "The nesting count and the small calls in Rust, Go and TypeScript: free where they can be": "optimize-runtimes",
    "Reader::enter_struct counts up and down in memory, give it the writer's form": "optimize-runtimes",
    "加个新功能，支持这种集合": "feature",
    "远程分支也研究一下看看哪些可以删就删了呗": "housekeeping",
    "tmp下的实验目录看看哪些能删": "housekeeping",
    "以后的想法记成 issue 评论": "track-work",
    "怎么变成v5.0的里程碑了": "track-work",
    "看看agents.md和skills之类的有什么需要调整的": "audit-layout",
    "NINO029 fires on a type that is fine": "audit-analyzer",
    "the JIT refuses inlines in this read: too many locals": "optimize",
    "the first NativeAOT publish of a tree ends in MSB4022": "platforms",
    "Nino.Codegen.Integration.Tests fails here: package bufio is not in std": "verify",
}
SILENT = ["进度如何", "继续任务，之前进度如何", "好的"]
CSHARP_ONLY = {  # edits that must not load the skills of the other languages
    "runtimes/csharp/src/Nino.Core/CompilerServices/NinoUnsafe.cs": {"audit-core", "optimize", "audit-security", "feature"},
    "runtimes/csharp/src/Nino.Core/Internal/Collections/Traversal/NinoRuns.cs": {"storage-layer", "optimize", "audit-core"},
    "runtimes/csharp/src/Nino.Core/Formatters/Collections/Sequences/ListFormatter.cs": {"storage-layer", "optimize"},
    "runtimes/csharp/src/Nino.Generator/Generation/Emit/BodyEmitter.cs": {"audit-generated-code", "optimize", "audit-generator"},
    "runtimes/csharp/tests/Nino.UnitTests/Layout/BlockCopyTests.cs": {"feature"},
    "runtimes/csharp/tests/Nino.Fuzz/Program.cs": {"audit-security"},
    "runtimes/csharp/tools/CodeGen/Program.cs": {"audit-code"},
    "runtimes/csharp/benchmarks/asm/asm.py": {"benchmark"},
    "runtimes/csharp/Directory.Packages.props": {"audit-ci"},
}
EDITS = {
    "runtimes/go/reader.go": {"audit-runtimes", "optimize-runtimes", "audit-security"},
    "runtimes/rust/src/lib.rs": {"audit-runtimes", "optimize-runtimes", "audit-security"},
    "runtimes/typescript/src/nino.ts": {"audit-runtimes", "optimize-runtimes", "audit-security"},
    "runtimes/csharp/src/Nino.Codegen/Options.cs": {"audit-runtimes", "audit-generated-code"},
    "tests/conformance/README.md": {"wire-format"},
    ".github/workflows/ci.yml": {"audit-ci"},
    "README.md": {"audit-docs"},
    ".claude/skills/verify/SKILL.md": {"audit-layout"},
}
COMMANDS = {
    "git push origin x": {"verify"},
    "gh pr create --title x": {"verify"},
    "git branch -D old": {"housekeeping"},
    "gh api repos/JasonXuDeveloper/Nino/issues -f title=x": {"track-work"},
}


def named(**event):
    """The skills the hook names for an event, in a session of its own."""
    event["session_id"] = "test-" + uuid.uuid4().hex
    with tempfile.TemporaryDirectory() as temporary:  # where the hook remembers what it has named
        run = subprocess.run([sys.executable, os.path.join(HOOKS, "skill-hint.py")], input=json.dumps(event), text=True,
                             capture_output=True, check=True, env={**os.environ, "CLAUDE_PROJECT_DIR": ROOT, "TMPDIR": temporary})
    if not run.stdout:
        return []
    text = json.loads(run.stdout)["hookSpecificOutput"]["additionalContext"]
    skills = re.search(r"if not loaded yet: ([\w, -]+)\.", text)
    return skills.group(1).split(", ") if skills else []


def copilot(session, temporary, **event):
    """The hook as GitHub Copilot's CLI runs it: its variable set, its field names, one session."""
    run = subprocess.run([sys.executable, os.path.join(HOOKS, "skill-hint.py")], text=True, capture_output=True, check=True,
                         input=json.dumps({**event, "session_id": session}),
                         env={**os.environ, "CLAUDE_PROJECT_DIR": ROOT, "COPILOT_PROJECT_DIR": ROOT, "TMPDIR": temporary})
    return run.stdout


def edited(path):
    return set(named(hook_event_name="PreToolUse", tool_name="Edit", tool_input={"file_path": os.path.join(ROOT, path)}))


class SkillHintTests(unittest.TestCase):
    def test_prompts(self):
        for prompt, skill in PROMPTS.items():
            with self.subTest(prompt=prompt):
                self.assertIn(skill, named(hook_event_name="UserPromptSubmit", prompt=prompt))

    def test_prompts_without_work_name_nothing(self):
        for prompt in SILENT:
            with self.subTest(prompt=prompt):
                self.assertEqual([], named(hook_event_name="UserPromptSubmit", prompt=prompt))

    def test_edits(self):
        for path, skills in {**CSHARP_ONLY, **EDITS}.items():
            with self.subTest(path=path):
                self.assertLessEqual(skills, edited(path))

    def test_csharp_edits_load_no_other_language(self):
        for path in CSHARP_ONLY:
            with self.subTest(path=path):
                self.assertFalse({"audit-runtimes", "optimize-runtimes"} & edited(path))

    def test_commands(self):
        for command, skills in COMMANDS.items():
            with self.subTest(command=command):
                self.assertLessEqual(skills, set(named(hook_event_name="PreToolUse", tool_name="Bash", tool_input={"command": command})))

    def test_copilot_gets_the_prompt_skills_with_its_first_tool_call(self):
        with tempfile.TemporaryDirectory() as temporary:
            self.assertEqual("", copilot("c", temporary, hook_event_name="UserPromptSubmit", prompt="这个集合怎么还在逐个添加"))
            path = os.path.join(ROOT, "runtimes/csharp/src/Nino.Core/IO/Reader.cs")
            edit = {"hook_event_name": "PreToolUse", "tool_name": "Edit", "tool_input": {"path": path}}
            first = copilot("c", temporary, **edit)
            self.assertIn("storage-layer", first)
            self.assertIn("audit-security", first)
            self.assertEqual("", copilot("c", temporary, **edit))

    def test_a_written_task_gets_the_skills_of_its_paths_and_words(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = os.path.join(temporary, "task.md")
            with open(path, "w", encoding="utf-8") as f:
                f.write("Make Internal/Collections/Traversal/NinoRuns.cs and runtimes/go/reader.go agree.")
            out = subprocess.run([sys.executable, os.path.join(HOOKS, "skill-hint.py"), "--brief", path], text=True,
                                 capture_output=True, check=True).stdout
        for skill in ("storage-layer", "optimize", "optimize-runtimes", "audit-security"):
            self.assertIn(skill, out)
        self.assertIn("runtimes/go/AGENTS.md", out)

    def test_every_area_exists(self):
        source = open(os.path.join(HOOKS, "skill-hint.py"), encoding="utf-8").read()
        areas = source.split("AREAS = [", 1)[1].split("\n]", 1)[0]
        for prefix in re.findall(r'^    \("([^"]+)"', areas, re.M):
            if prefix.endswith("ab-request.txt"):  # on the test branch only
                continue
            with self.subTest(prefix=prefix):
                folder, start = os.path.split(prefix)
                self.assertTrue(any(n.startswith(start) for n in os.listdir(os.path.join(ROOT, folder) if folder else ROOT)))


if __name__ == "__main__":
    unittest.main()
