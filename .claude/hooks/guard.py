"""Role limits for the TenantManager agent team (PreToolUse hook).

Exit code 2 blocks the tool call and shows stderr to the agent.
Sessions that do not use one of the team roles are not restricted here.
"""
import json
import os
import re
import sys

ROLES = {"orquestador", "implementador", "tester", "revisor"}

GIT_READ = r"(?:git (status|diff|log|show|blame|ls-files|rev-parse|grep)( .*)?|git branch --show-current)"
FILTERS = r"(cd|head|tail|grep|rg|wc|cat|ls|pwd|echo|true)( .*)?"
DOTNET = r"dotnet (build|test|restore|--version|--info)( .*)?"
DOTNET_EF = r"dotnet ef migrations (add|list|remove|has-pending-model-changes)( .*)?"

COMMANDS = {
    "orquestador": [GIT_READ, FILTERS],
    "revisor": [GIT_READ, FILTERS],
    "tester": [GIT_READ, FILTERS, DOTNET],
    "implementador": [GIT_READ, FILTERS, DOTNET, DOTNET_EF],
}

VAULT_WRITABLE = (
    "fuentes/proyectos/tenantmanager/resultados",
    "fuentes/proyectos/tenantmanager/peticiones",
    "conocimiento/proyectos/tenantmanager",
    "conocimiento/proyectos/bitacora",
)


def block(message):
    print(f"Blocked by the agent team guard: {message}", file=sys.stderr)
    sys.exit(2)


def inside(path, folder):
    try:
        return os.path.commonpath([path, folder]) == folder
    except ValueError:
        return False


def check_edit(role, raw_path, cwd, root):
    if not raw_path:
        block("missing file path.")
    path = os.path.realpath(os.path.join(cwd, os.path.expanduser(raw_path)))

    if role == "orquestador":
        vault = os.environ.get("TENANTMANAGER_VAULT", "")
        vault = os.path.realpath(vault) if vault else ""
        if vault and any(inside(path, os.path.join(vault, d)) for d in VAULT_WRITABLE):
            return
        block("the orquestador only writes reports and logs in the vault. Delegate code changes.")

    if role == "tester":
        if inside(path, os.path.join(root, "tests")):
            return
        block("the tester only edits files in tests/. Explain the problem instead of fixing it.")

    if role == "implementador":
        if not inside(path, root):
            block("the implementador only edits files in this repository.")
        for folder in ("tests", "docs/specs", ".claude", ".git", ".github"):
            if inside(path, os.path.join(root, folder)):
                block(f"the implementador cannot edit {folder}/. Report what should change.")
        return

    block(f"the {role} is read-only.")


def check_command(role, tool_input):
    if tool_input.get("dangerouslyDisableSandbox"):
        block("commands must run inside the sandbox.")
    command = tool_input.get("command", "").strip()
    simplified = re.sub(r"2>&1|2>\s*/dev/null", " ", command)
    # Quoted text cannot start another command, except for $ and backticks.
    if re.search(r"[`<>\n]|\$\(|\$\{", simplified):
        block("redirections, substitutions and multi-line commands are not allowed.")
    unquoted = re.sub(r"'[^']*'|\"[^\"]*\"", lambda m: re.sub(r"[|&;]", " ", m.group()), simplified)
    for part in re.split(r"&&|\|\||[|;&]", unquoted):
        part = " ".join(part.split())
        if not part:
            continue
        if not any(re.fullmatch(p, part) for p in COMMANDS[role]):
            block(f"the {role} cannot run `{part}`.")
        if part.startswith("rg ") and re.search(r" (--pre|--hostname-bin)", part):
            block("that rg option can run programs.")
        if re.match(r"dotnet (build|test) ", part + " ") and " -m:1" not in part:
            block("add -m:1. Parallel MSBuild nodes hang inside the sandbox.")
        if part.startswith("git ") and re.search(r" (--o[pu]|--ext|--textconv|-O)", part):
            block("that git option can write files or run programs.")


def main():
    data = json.load(sys.stdin)
    role = data.get("agent_type")
    if role not in ROLES:
        return
    root = os.path.realpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
    tool = data.get("tool_name")
    tool_input = data.get("tool_input") or {}
    if tool == "Bash":
        check_command(role, tool_input)
    elif tool in ("Edit", "Write", "NotebookEdit"):
        path = tool_input.get("file_path") or tool_input.get("notebook_path")
        check_edit(role, path, data.get("cwd") or root, root)
    else:
        block(f"unexpected tool {tool}.")


try:
    main()
except Exception as error:  # Fail closed.
    block(f"guard error: {error}")
