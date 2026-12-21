"""Reading tools: boxes drawn on a picture of the label, each one a code or a text to read there (as SICK Nova tools).

The tools file (reading-tools.json, written by Smart Track's Reading tools editor)::

    {"version": 1, "picture": {"width": 640, "height": 480},
     "tools": [{"name": "Carton", "kind": "code", "box": [x, y, w, h], "code_type": "code128",
                "pattern": "####################", "required": true, "barcode": true},
               {"name": "Batch", "kind": "text", "box": [...], "chars": "digits", "custom": "",
                "dot_print": false, "pattern": "#######", "required": true, "barcode": false}]}

The label is always in the same place (a fixed box, scaled when a picture has another size than the one the
boxes were drawn on). One tool is the barcode. Each tool read is sent as a field of its name (a code tool also
with <name>.Grade and <name>.Info); the field Check says OK, or FAIL and which tools did not pass:
a required tool not read, a value not of its pattern, a code below the minimum grade.
"""

from __future__ import annotations

import json
import re
import time
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from .codes import CODE_TYPES, decode_all, is_type, mask_pattern, matches_mask, valid_mask

TOOL_KINDS = ("code", "text")
TEXT_CHARS = ("any", "digits", "letters", "alnum", "custom")
MAX_TOOLS = 8
_NAME = re.compile(r"^[A-Za-z][A-Za-z0-9_-]{0,31}$")
_RESERVED = {"ocr", "score", "count", "img", "check", "barcode", "labeldn", "labeldnfrom"}


@dataclass(frozen=True)
class Tool:
    name: str
    kind: str
    box: tuple[int, int, int, int]
    code_type: str = "any"
    chars: str = "any"
    custom: str = ""
    dot_print: bool = False
    pattern: str = ""
    required: bool = True
    barcode: bool = False


@dataclass(frozen=True)
class ToolSet:
    width: int
    height: int
    tools: tuple[Tool, ...]

    @property
    def barcode(self) -> Tool:
        return next(t for t in self.tools if t.barcode)


@dataclass(frozen=True)
class ToolResult:
    tool: Tool
    value: str          # "" when not read
    score: float        # 0-100: 100 for a code, the recogniser's confidence for a text
    grade: int | None   # code tools
    info: str
    problem: str        # "" when it passes: "not read", "format", "grade 1", "bad characters"

    @property
    def ok(self) -> bool:
        return not self.problem


def load_tools(path: Path) -> ToolSet:
    """The tools file, checked: a ValueError says what is wrong with it."""
    try:
        data = json.loads(Path(path).read_text(encoding="utf-8-sig"))
    except (OSError, json.JSONDecodeError) as error:
        raise ValueError(f"the reading tools file cannot be read: {error}") from error
    return parse_tools(data)


def parse_tools(data: dict) -> ToolSet:
    if not isinstance(data, dict) or data.get("version") != 1:
        raise ValueError("the reading tools file is not version 1")
    picture = data.get("picture") or {}
    width, height = picture.get("width"), picture.get("height")
    if not all(isinstance(v, int) and 16 <= v <= 20000 for v in (width, height)):
        raise ValueError("the reading tools file needs the picture's width and height")
    raw = data.get("tools")
    if not isinstance(raw, list) or not 1 <= len(raw) <= MAX_TOOLS:
        raise ValueError(f"the reading tools file needs 1 to {MAX_TOOLS} tools")
    tools = tuple(_tool(item, width, height) for item in raw)
    if len({t.name.lower() for t in tools}) != len(tools):
        raise ValueError("each reading tool needs its own name")
    if sum(t.barcode for t in tools) != 1:
        raise ValueError("exactly one reading tool must be the barcode")
    return ToolSet(width, height, tools)


def _tool(item: dict, width: int, height: int) -> Tool:
    if not isinstance(item, dict):
        raise ValueError("a reading tool is not an object")
    name = item.get("name")
    if not isinstance(name, str) or not _NAME.match(name) or name.lower() in _RESERVED:
        raise ValueError(f"a reading tool's name is a letter, then letters, digits, '_' or '-' (32 at most), not one of"
                         f" the reader's own fields: {name!r}")
    kind = item.get("kind")
    if kind not in TOOL_KINDS:
        raise ValueError(f"{name}: kind is code or text")
    box = item.get("box")
    if not (isinstance(box, list) and len(box) == 4 and all(isinstance(v, int) for v in box)):
        raise ValueError(f"{name}: box is [x, y, width, height] in pixels")
    x, y, w, h = box
    if w < 8 or h < 8 or x < 0 or y < 0 or x + w > width or y + h > height:
        raise ValueError(f"{name}: the box must be inside the picture and at least 8 x 8 pixels")
    code_type = item.get("code_type", "any")
    chars = item.get("chars", "any")
    custom = item.get("custom", "")
    pattern = item.get("pattern", "")
    if code_type not in CODE_TYPES:
        raise ValueError(f"{name}: unknown code type {code_type!r}")
    if chars not in TEXT_CHARS or not isinstance(custom, str) or (chars == "custom" and not custom.strip()):
        raise ValueError(f"{name}: the text characters are any, digits, letters, alnum, or custom with the characters")
    if not isinstance(pattern, str) or (pattern and not valid_mask(pattern)):
        raise ValueError(f"{name}: the pattern may use letters, digits, '#', '@', '*', '_', '.', '/', ':' and '-'")
    dot_print, required, barcode = (item.get(key, default) for key, default in
                                    (("dot_print", False), ("required", True), ("barcode", False)))
    if not all(isinstance(flag, bool) for flag in (dot_print, required, barcode)):
        raise ValueError(f"{name}: dot_print, required and barcode are true or false")
    return Tool(name, kind, (x, y, w, h), code_type=code_type, chars=chars, custom=custom, dot_print=dot_print,
                pattern=pattern, required=required, barcode=barcode)


def crop(image: np.ndarray, tool: Tool, tools: ToolSet) -> np.ndarray:
    """The tool's box in this picture (scaled when the picture's size differs from the one the boxes were drawn on)."""
    sx, sy = image.shape[1] / tools.width, image.shape[0] / tools.height
    x, y, w, h = tool.box
    left, top = max(0, int(x * sx)), max(0, int(y * sy))
    right, bottom = min(image.shape[1], int((x + w) * sx + 0.999)), min(image.shape[0], int((y + h) * sy + 0.999))
    return image[top:bottom, left:right]


def _allowed(tool: Tool) -> set[str] | None:
    from .reader import CHAR_SETS

    if tool.chars == "any":
        return None
    return set(tool.custom.replace(" ", "")) if tool.chars == "custom" else set(CHAR_SETS[tool.chars])


def read_tool(image: np.ndarray, tool: Tool, tools: ToolSet, ocr, decoder: str = "balanced",
              timeout_ms: int = 0, min_grade: int = 0) -> ToolResult:
    """One tool on one picture: its value and whether it passes."""
    from .reader import join_dots

    part = crop(image, tool, tools)
    if tool.kind == "code":
        found = decode_all(part, decoder, lambda codes: any(is_type(c, tool.code_type) for c in codes), timeout_ms)
        code = next((c for c in found if is_type(c, tool.code_type)), None)
        if code is None:
            return ToolResult(tool, "", 0.0, None, "", "not read" if tool.required else "")
        problem = "format" if tool.pattern and not matches_mask(tool.pattern, code.text) \
            else f"grade {code.grade}" if min_grade and code.grade < min_grade else ""
        return ToolResult(tool, code.text, 100.0, code.grade, code.info, problem)

    image = join_dots(part) if tool.dot_print else part
    # A box is usually drawn around one line: recognising it alone takes ~50 ms. Finding the lines first (~0.7 s) only
    # when that gives nothing of the pattern (or nothing sure without one): a box with several lines.
    value, confidence, problem = _text_value(tool, _single_line(ocr, image))
    if problem or (not tool.pattern and confidence < SURE):
        found = _text_value(tool, _lines(ocr, image))
        if not found[2] or problem == "not read":
            value, confidence, problem = found
    if problem:
        return ToolResult(tool, value if problem == "bad characters" else "", 0.0, None, "",
                          problem if tool.required or problem == "bad characters" else "")
    return ToolResult(tool, value, round(max(0.0, min(1.0, confidence)) * 100, 2), None, "", "")


SURE = 0.8


def _single_line(ocr, image: np.ndarray) -> list[tuple[str, float]]:
    found, _ = ocr(image, use_det=False, use_cls=False)
    return [(str(line[0]), float(line[1])) for line in (found or []) if line[0]]


def _lines(ocr, image: np.ndarray) -> list[tuple[str, float]]:
    found, _ = ocr(image)
    return [(str(line[1]), float(line[2])) for line in (found or []) if line[1]]


def _text_value(tool: Tool, lines: list[tuple[str, float]]) -> tuple[str, float, str]:
    """The value of a text tool from the lines read in its box, its confidence, and why it does not pass ("" when it does)."""
    allowed = _allowed(tool)
    if tool.pattern:
        pattern = mask_pattern(tool.pattern)
        for text, score in lines:
            match = pattern.search(text) or pattern.search(text.replace(" ", ""))
            if match:
                return match.group(0), score, ""
        return "", 0.0, "format" if lines else "not read"
    if not lines:
        return "", 0.0, "not read"
    value = " ".join(t for t, _ in lines) if allowed is None else "".join(t.replace(" ", "") for t, _ in lines)
    if allowed is not None and any(c not in allowed for c in value):
        return value, 0.0, "bad characters"
    return value, min(score for _, score in lines), ""


def read_tools(image: np.ndarray, tools: ToolSet, ocr, decoder: str = "balanced", timeout_ms: int = 0,
               min_grade: int = 0) -> tuple[list[ToolResult], float]:
    start = time.perf_counter()
    results = [read_tool(image, tool, tools, ocr, decoder, timeout_ms, min_grade) for tool in tools.tools]
    return results, (time.perf_counter() - start) * 1000


def check_text(results: list[ToolResult]) -> str:
    """'OK', or 'FAIL: Batch not read, Carton format' (each item starts with the tool's name)."""
    problems = [f"{r.tool.name} {r.problem}" for r in results if r.problem]
    return "OK" if not problems else "FAIL: " + ", ".join(problems)
