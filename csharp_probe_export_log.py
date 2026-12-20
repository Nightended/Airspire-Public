"""Gate the pinned Godot 4.5.1 Mono exporter log before Xcode."""
import csv
import re
import sys
from pathlib import Path

LATE_EDITOR_GET = (
    'ERROR: Condition "!EditorSettings::get_singleton() || '
    '!EditorSettings::get_singleton()->has_setting(p_setting)" is true. Returning: Variant()'
)
LATE_STACK = "at: _EDITOR_GET (editor/settings/editor_settings.cpp:1514)"
EXPORT_DONE = re.compile(r"\[\s*DONE\s*\]\s+export")
ANSI = re.compile(r"\x1b\[[0-9;]*m")


def build_errors(root):
    """Only emit compiler error lines from this build's isolated Godot logs."""
    seen = set()
    for path in sorted(root.rglob("*")):
        if path.name.lower() not in {"msbuild_log.txt", "msbuild_issues.csv", "msbuild.log", "retry.log"}:
            continue
        if path.is_symlink() or not path.is_file():
            continue
        with path.open(encoding="utf-8-sig", errors="replace") as stream:
            for line in stream:
                message = ANSI.sub("", line).strip()
                if path.suffix == ".csv":
                    fields = next(csv.reader([message]), [])
                    if not fields or fields[0].casefold() != "error":
                        continue
                    message = " | ".join(fields)
                elif not re.search(r"\berror(?:\s+[A-Z]+\d+)?\s*:", message, re.I):
                    continue
                message = message.replace(str(root), "<work>")[:1200]
                if message not in seen:
                    seen.add(message)
                    yield message
                    if len(seen) == 12:
                        return


def inspect_export_log(text):
    """Return whether the one known post-completion diagnostic was observed."""
    lines = [ANSI.sub("", line).strip() for line in text.splitlines()]
    end = [idx for idx, line in enumerate(lines) if EXPORT_DONE.fullmatch(line)]
    if len(end) != 1:
        raise ValueError("Expected one Godot export completion marker")
    errors = [idx for idx, line in enumerate(lines) if "ERROR:" in line]
    if not errors:
        return False
    idx = errors[0]
    if (len(errors) != 1 or idx <= end[0] or lines[idx] != LATE_EDITOR_GET
            or idx + 1 == len(lines) or lines[idx + 1] != LATE_STACK):
        raise ValueError(f"Unexpected Godot export diagnostic at log line {idx + 1}")
    return True


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "--build-errors":
        messages = list(build_errors(Path(sys.argv[2])))
        for message in messages:
            print("MSBUILD: " + message)
        sys.exit(0 if messages else 1)
    try:
        if inspect_export_log(Path(sys.argv[1]).read_text(encoding="utf-8", errors="replace")):
            print("Known late Godot 4.5.1 editor diagnostic; proceeding to artifact checks only.")
    except (OSError, ValueError) as exc:
        raise SystemExit(f"Godot log validation failed: {exc}")
