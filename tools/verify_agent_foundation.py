"""Offline, read-only roadmap consistency check; no third-party dependencies."""
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
REQUIRED = ("AGENTS.md", "Docs/roadmap/README.md", "Docs/roadmap/architecture.md",
            "Docs/roadmap/phases.md", "Docs/roadmap/agent-loop.md",
            "Docs/roadmap/phases.json", ".agents/skills/rekordbot-phase/SKILL.md")
STATUSES = {"pending", "ready", "in_progress", "blocked", "done"}

def validate(data):
    if not isinstance(data, dict) or data.get("schema_version") != 1:
        return ["unsupported manifest schema"]
    phases = data.get("phases")
    if not isinstance(phases, list) or not phases:
        return ["phases must be a nonempty list"]
    errors = []
    by_id = {}
    for phase in phases:
        if not isinstance(phase, dict):
            errors.append("phase must be an object")
            continue
        pid = phase.get("id")
        if not isinstance(pid, str) or not pid or pid in by_id:
            errors.append(f"invalid or duplicate phase id: {pid}")
            continue
        by_id[pid] = phase
        if not isinstance(phase.get("title"), str) or not phase["title"].strip():
            errors.append(f"{pid}: title required")
        status = phase.get("status")
        if not isinstance(status, str) or status not in STATUSES:
            errors.append(f"{pid}: invalid status")
        evidence = phase.get("evidence")
        if not isinstance(evidence, list) or any(not isinstance(e, str) or not e.strip() for e in evidence):
            errors.append(f"{pid}: invalid evidence list")
        elif status == "done" and not evidence:
            errors.append(f"{pid}: done without evidence")
    graph = {}
    for pid, phase in by_id.items():
        deps = phase.get("depends_on")
        if not isinstance(deps, list) or any(not isinstance(d, str) for d in deps):
            errors.append(f"{pid}: invalid dependencies")
            deps = []
        if len(deps) != len(set(deps)):
            errors.append(f"{pid}: duplicate dependencies")
        graph[pid] = deps
        for dep in deps:
            if dep not in by_id:
                errors.append(f"{pid}: unknown dependency {dep}")
            elif phase.get("status") in ("ready", "in_progress", "done") and by_id[dep].get("status") != "done":
                errors.append(f"{pid}: dependency not done: {dep}")
    active, visited = set(), set()
    def visit(pid):
        if pid in active:
            errors.append(f"dependency cycle at {pid}")
            return
        if pid in visited or pid not in graph:
            return
        active.add(pid)
        for dep in graph[pid]:
            visit(dep)
        active.remove(pid)
        visited.add(pid)
    for pid in graph:
        visit(pid)
    return errors

def main():
    errors = [f"missing {path}" for path in REQUIRED if not (ROOT / path).is_file()]
    try:
        data = json.loads((ROOT / "Docs/roadmap/phases.json").read_text(encoding="utf-8"))
        errors += validate(data)
        phase_doc = (ROOT / "Docs/roadmap/phases.md").read_text(encoding="utf-8")
        if isinstance(data, dict) and isinstance(data.get("phases"), list):
            for phase in data["phases"]:
                if isinstance(phase, dict) and isinstance(phase.get("id"), str) and f"| {phase['id']} " not in phase_doc:
                    errors.append(f"missing documented phase: {phase['id']}")
    except (OSError, ValueError) as exc:
        errors.append(str(exc))
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    print("Roadmap foundation: consistent (not a product test).")
    return 0

if __name__ == "__main__":
    sys.exit(main())
