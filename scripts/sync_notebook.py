import datetime
import fnmatch
import os
import re
import subprocess
import sys
from collections import defaultdict
from pathlib import Path

import requests

# ====== 設定エリア（MC2CheckerGui-WinUI 最適化版） ======
INCLUDE_EXTS = {
    ".cs", ".xaml", ".csproj", ".sln", ".slnx", ".props", ".targets",
    ".appxmanifest", ".manifest", ".md", ".ps1", ".py", ".xml", ".json",
}

EXCLUDE_DIRS = {
    ".git", ".github", ".vs", "bin", "obj", "packages",
    "TestResults", "node_modules", "publish", "x64", "x86", "ARM64",
    "Assets", "scripts",
}

EXCLUDE_FILE_PATTERNS = [
    "*.g.cs", "*.g.i.cs", "*.designer.cs", "*.AssemblyInfo.cs",
    "*.user", "*.suo", "*.lock.json", "package-lock.json",
    "*secret*", "*credential*", "*token*", "appsettings*.json",
    ".env*", "*.pfx", "*.key", "sync_notebook.py",
]

MAX_FILE_BYTES = 300_000  # 300KB超のファイルはノイズ防止のためスキップ

# ファイル名・サブフォルダ名に対して上から順に判定（親フォルダ名 MC2CheckerGui-WinUI での誤爆を防止）
CATEGORY_RULES = [
    (
        "MC2_01_Project_Config",
        [
            r"\.(sln|slnx|csproj|appxmanifest|manifest|props|targets)$",
            r"(^|/)(App\.xaml(\.cs)?|Program\.cs|launchSettings\.json|README.*\.md)$",
        ],
    ),
    (
        "MC2_02_UI_Views",
        [
            r"(^|/)(Views|Controls|Converters|Styles|Themes)/",
            r"(^|/)MainWindow\.xaml(\.cs)?$",
            r"(^|/)MainViewModel\.cs$",
            r"(^|/)Helpers/(DarkWindow|DragCursor|FlagIcon|TrayIcon)Helper\.cs$",
            r"\.xaml(\.cs)?$",
        ],
    ),
    (
        "MC2_05_AutoMonitor_Router",
        [
            r"(^|/)[^/]*AutoMonitor[^/]*$",
        ],
    ),
    (
        "MC2_03_SpeedTest",
        [
            r"(^|/)[^/]*(Speed|NetworkProbe|ToolDownload|RegionMatcher|TestMode)[^/]*$",
        ],
    ),
    (
        "MC2_04_Connections_Mihomo",
        [
            r"(^|/)[^/]*(Connection|Mihomo|Subscription|Router|MrsConverter|Rule)[^/]*$",
        ],
    ),
]
DEFAULT_CATEGORY = "MC2_06_Core_Models_Other"
OVERVIEW_DOC = "MC2_00_Overview_and_Tree"

EXT_TO_LANG = {
    ".cs": "csharp", ".xaml": "xml", ".csproj": "xml", ".xml": "xml",
    ".appxmanifest": "xml", ".manifest": "xml", ".slnx": "xml",
    ".json": "json", ".ps1": "powershell", ".py": "python",
    ".md": "markdown", ".sln": "text",
}
FENCE = "`" * 3
# ========================================================


def run_git(args: list[str]) -> str:
    res = subprocess.run(
        ["git", *args],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=True,
    )
    return res.stdout


def is_tracked_file(rel_path: str) -> bool:
    norm = rel_path.replace("\\", "/")
    parts = norm.split("/")
    if any(p in EXCLUDE_DIRS for p in parts[:-1]):
        return False

    name = parts[-1]
    ext = Path(name).suffix.lower()
    if ext not in INCLUDE_EXTS:
        return False

    name_lower = name.lower()
    for pat in EXCLUDE_FILE_PATTERNS:
        if fnmatch.fnmatch(name_lower, pat.lower()):
            return False

    return True


def classify_file(rel_path: str) -> str:
    norm = rel_path.replace("\\", "/")
    for category, patterns in CATEGORY_RULES:
        for pat in patterns:
            if re.search(pat, norm, re.IGNORECASE):
                return category
    return DEFAULT_CATEGORY


def build_file_block(rel_path: str) -> str | None:
    p = Path(rel_path)
    if not p.exists() or not p.is_file():
        return None
    size = p.stat().st_size
    if size > MAX_FILE_BYTES:
        print(f"[SKIP] {rel_path} ({size} bytes > limit)")
        return None

    try:
        content = p.read_text(encoding="utf-8")
    except UnicodeDecodeError:
        try:
            content = p.read_text(encoding="utf-8-sig")
        except UnicodeDecodeError:
            print(f"[SKIP] {rel_path} (binary or unsupported encoding)")
            return None

    lang = EXT_TO_LANG.get(p.suffix.lower(), "")
    lines = [
        f"=== FILE_START: {rel_path} ===",
        f"## {rel_path}",
        f"{FENCE}{lang}",
        content.rstrip("\n"),
        FENCE,
        f"=== FILE_END: {rel_path} ===",
    ]
    return "\n".join(lines)


def build_header_block(doc_name: str, commit_sha: str, commit_msg: str) -> str:
    now_jst = (datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(hours=9)).strftime(
        "%Y-%m-%d %H:%M JST"
    )
    return "\n".join([
        "=== HEADER_START ===",
        f"# {doc_name}",
        f"- Last Updated: {now_jst}",
        f"- Commit: {commit_sha[:8]} ({commit_msg})",
        "=== HEADER_END ===",
    ])


def build_overview_block(all_files: list[str]) -> str:
    by_cat: dict[str, list[str]] = defaultdict(list)
    for f in sorted(all_files):
        by_cat[classify_file(f)].append(f)

    lines = [
        "=== FILE_START: _PROJECT_INDEX ===",
        "## Repository Structure & Document Mapping",
        "",
    ]
    for cat in sorted(by_cat.keys()):
        lines.append(f"### {cat} ({len(by_cat[cat])} files)")
        for f in by_cat[cat]:
            lines.append(f"- {f}")
        lines.append("")
    lines.append("=== FILE_END: _PROJECT_INDEX ===")
    return "\n".join(lines)


def post_to_gas(url: str, payload: dict) -> dict:
    resp = requests.post(url, json=payload, timeout=180, allow_redirects=True)
    resp.raise_for_status()
    data = resp.json()
    if not data.get("ok"):
        raise RuntimeError(f"GAS returned error: {data}")
    return data


def get_all_tracked_files() -> list[str]:
    out = run_git(["ls-files"])
    return [line.strip() for line in out.splitlines() if line.strip() and is_tracked_file(line.strip())]


def get_diff_changes(before_sha: str, after_sha: str) -> tuple[set[str], set[str]]:
    out = run_git(["diff", "--name-status", "-M", before_sha, after_sha])
    upserts: set[str] = set()
    deletes: set[str] = set()

    for line in out.splitlines():
        if not line.strip():
            continue
        parts = line.split("\t")
        status = parts[0]
        if status.startswith("R") and len(parts) >= 3:
            old_p, new_p = parts[1], parts[2]
            if is_tracked_file(old_p):
                deletes.add(old_p)
            if is_tracked_file(new_p):
                upserts.add(new_p)
        elif status.startswith("C") and len(parts) >= 3:
            new_p = parts[2]
            if is_tracked_file(new_p):
                upserts.add(new_p)
        elif status == "D" and len(parts) >= 2:
            if is_tracked_file(parts[1]):
                deletes.add(parts[1])
        elif len(parts) >= 2:
            if is_tracked_file(parts[1]):
                upserts.add(parts[1])

    return upserts, deletes


def main() -> None:
    gas_url = os.environ["GAS_WEBAPP_URL"]
    gas_token = os.environ["GAS_SYNC_TOKEN"]
    sync_mode = os.environ.get("SYNC_MODE", "auto").lower()
    before_sha = os.environ.get("BEFORE_SHA", "")
    after_sha = os.environ.get("AFTER_SHA", "HEAD")

    commit_sha = run_git(["rev-parse", "HEAD"]).strip()
    commit_msg = run_git(["log", "-1", "--pretty=%s"]).strip()

    is_full = (
        sync_mode == "full"
        or not before_sha
        or before_sha == "0" * 40
    )

    all_files = get_all_tracked_files()
    cat_upserts: dict[str, list[dict]] = defaultdict(list)
    cat_deletes: dict[str, list[str]] = defaultdict(list)

    if is_full:
        print(f"[INFO] Running FULL sync ({len(all_files)} tracked files)")
        for path in sorted(all_files):
            block = build_file_block(path)
            if block:
                cat_upserts[classify_file(path)].append({"path": path, "block": block})
        target_categories = sorted(cat_upserts.keys())
        send_mode = "full"
    else:
        upserts, deletes = get_diff_changes(before_sha, after_sha)
        if not upserts and not deletes:
            print("[INFO] No tracked source files changed. Nothing to sync.")
            return

        print(f"[INFO] Running PATCH sync (upserts={len(upserts)}, deletes={len(deletes)})")
        for path in sorted(upserts):
            block = build_file_block(path)
            if block:
                cat_upserts[classify_file(path)].append({"path": path, "block": block})
        for path in sorted(deletes):
            cat_deletes[classify_file(path)].append(path)

        target_categories = sorted(set(cat_upserts.keys()) | set(cat_deletes.keys()))
        send_mode = "patch"

    # 1. 変更があったカテゴリ（または全カテゴリ）のドキュメントだけを更新
    for cat in target_categories:
        payload = {
            "token": gas_token,
            "docName": cat,
            "mode": send_mode,
            "headerBlock": build_header_block(cat, commit_sha, commit_msg),
            "upserts": cat_upserts[cat],
            "deletes": cat_deletes[cat],
        }
        res = post_to_gas(gas_url, payload)
        print(
            f"[OK] {cat}: mode={res['mode']}, upserts={res['upserts']}, "
            f"deletes={res['deletes']}, chars={res['chars']}"
        )

    # 2. 全体ツリー・索引ドキュメントを更新
    overview_payload = {
        "token": gas_token,
        "docName": OVERVIEW_DOC,
        "mode": "full",
        "headerBlock": build_header_block(OVERVIEW_DOC, commit_sha, commit_msg),
        "upserts": [{"path": "_PROJECT_INDEX", "block": build_overview_block(all_files)}],
        "deletes": [],
    }
    res = post_to_gas(gas_url, overview_payload)
    print(f"[OK] {OVERVIEW_DOC}: chars={res['chars']}")


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        print(f"[ERROR] {exc}", file=sys.stderr)
        sys.exit(1)
