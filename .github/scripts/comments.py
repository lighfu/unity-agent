"""Strip comments in shipping sources without changing the checkout or line numbering."""
import ast
from functools import lru_cache
import io
from pathlib import PurePosixPath
import re
import tokenize


SHADERS = {".shader", ".compute", ".glsl", ".glslinc", ".cg", ".cginc", ".hlsl",
           ".hlsli", ".lilblock", ".lilcontainer", ".raytrace", ".shaderinc"}
DEFINITIONS = {".scmodule", ".asmdef", ".asmref", ".json", ".jsonc", ".inputactions"}
MARKUP = {".xml", ".uxml", ".svg", ".html"}
SOURCE = SHADERS | DEFINITIONS | MARKUP | {".cs", ".py", ".uss", ".css", ".po", ".pot"}


@lru_cache(maxsize=1)
def _csharp():
    try:
        from tree_sitter import Language, Parser, Query, QueryCursor
        import tree_sitter_c_sharp
    except ImportError as e:
        raise ValueError("python -m pip install -r distribution/requirements.txt を実行してください") from e
    lang = Language(tree_sitter_c_sharp.language())
    return Parser(lang), QueryCursor(Query(lang, "(comment) @comment (preproc_arg) @directive"))


def _spaces(raw):
    return re.sub(rb"[^\r\n]", b" ", raw)


def _cs(data):
    parser, cursor = _csharp()
    tree = parser.parse(data)
    result = bytearray(data)
    captures = cursor.captures(tree.root_node)
    for node in captures.get("comment", ()):
        start, end = node.start_byte, node.end_byte
        result[start:end] = _spaces(data[start:end])
    for node in captures.get("directive", ()):
        if node.parent.type in {"preproc_region", "preproc_endregion"} and (
                b"//" in node.text or b"/*" in node.text):
            start, end = node.start_byte, node.end_byte
            result[start:end] = _spaces(data[start:end])
    return bytes(result)


def _python(text):
    lines = text.splitlines(keepends=True)
    tree = ast.parse(text)
    for token in tokenize.generate_tokens(io.StringIO(text).readline):
        if token.type == tokenize.COMMENT:
            row, col = token.start
            line = lines[row - 1]
            lines[row - 1] = line[:col] + " " * len(token.string) + line[token.end[1]:]
    # Remove standalone Python documentation strings. Keep runtime string literals.
    for node in ast.walk(tree):
        if not isinstance(node, (ast.Module, ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef)):
            continue
        if ast.get_docstring(node, clean=False) is None:
            continue
        doc = node.body[0]
        for i in range(doc.lineno - 1, doc.end_lineno):
            line = lines[i].encode()
            start = doc.col_offset if i == doc.lineno - 1 else 0
            end = doc.end_col_offset if i == doc.end_lineno - 1 else len(line)
            replacement = _spaces(line[start:end])
            if i == doc.lineno - 1 and (len(node.body) == 1 or
                    node.body[1].lineno == doc.end_lineno):
                replacement = b"0" + replacement[1:]
            lines[i] = (line[:start] + replacement + line[end:]).decode()
    result = "".join(lines)
    ast.parse(result)
    return result


def _shader(text, css=False):
    out = []
    i = 0
    while i < len(text):
        if text[i] in ('"', "'"):
            quote, j = text[i], i + 1
            while j < len(text) and text[j] != quote:
                j += 2 if text[j] == "\\" else 1
            if j >= len(text):
                raise ValueError("文字列の終端がありません")
            out.append(text[i:j + 1])
            i = j + 1
        elif text.startswith("/*", i):
            j = text.find("*/", i + 2)
            if j < 0:
                raise ValueError("ブロックコメントの終端がありません")
            out.append(re.sub(r"[^\r\n]", " ", text[i:j + 2]))
            i = j + 2
        elif not css and text.startswith("//", i):
            j = text.find("\n", i)
            if j < 0:
                j = len(text)
            out.append(re.sub(r"[^\r\n]", " ", text[i:j]))
            i = j
        else:
            out.append(text[i])
            i += 1
    return "".join(out)


def clean(name, data):
    ext = PurePosixPath(name).suffix.lower()
    if ext not in SOURCE:
        return data
    bom = b"\xef\xbb\xbf" if data.startswith(b"\xef\xbb\xbf") else b""
    raw = data[len(bom):]
    try:
        text = raw.decode("utf-8")
        if "\0" in text:
            raise ValueError("UTF-8 形式を確認してください")
        if ext == ".cs":
            return bom + _cs(raw)
        if ext == ".py":
            text = _python(text)
        elif ext in MARKUP:
            text = re.sub(r'<!\[CDATA\[.*?\]\]>|<!--.*?-->', lambda m:
                          re.sub(r"[^\r\n]", " ", m[0]) if m[0].startswith("<!--") else m[0],
                          text, flags=re.S)
        elif ext in {".po", ".pot"}:
            text = re.sub(r"(?m)^[ \t]*#[^\r\n]*", "", text)
        elif "/*" in text or "//" in text:
            text = _shader(text, css=ext in {".uss", ".css"})
        return bom + text.encode("utf-8")
    except (ValueError, SyntaxError, tokenize.TokenError) as error:
        raise ValueError(f"コメント除去に失敗しました {name}。構文と文字コードを確認してください。{error}") from error
