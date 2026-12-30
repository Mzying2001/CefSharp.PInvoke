"""Compare two Windows --settings observations and link them to a declaration report."""

import json
from pathlib import Path
import sys


def compare(official, replacement, declarations):
    methods = {row["windows"]["implementation"]: row for row in declarations
               if row["kind"] == "method" and row["windows"].get("implementation")}
    members = {(row["asset"], row["name"]): row for row in declarations if row["kind"] == "property"}
    links = []
    seen = set()
    for left, right in zip(official, replacement, strict=True):
        identity = ("type", "args", "owner", "property", "changed")
        key = (right["type"], tuple(right["args"]), right["property"])
        if key in seen or any(left[k] != right[k] for k in identity):
            raise ValueError(f"Different or duplicate settings observation: {key}")
        seen.add(key)
        for row in (left, right):
            if row["initial"] != row["restored"] or row["initial"] == row["changed"]:
                raise ValueError(f"Invalid mutation: {key}")
        if right["property"] == "BrowserSubprocessPath":
            if (Path(left["initial"]).name != "CefSharp.BrowserSubprocess.exe" or
                    Path(right["initial"]).parts[-2:] != ("subprocess", "Backend.Subprocess.exe")):
                raise ValueError(f"Unexpected subprocess deployment: {key}")
        elif left["initial"] != right["initial"]:
            raise ValueError(f"Different initial value: {key}")

        ctor, getter, setter = (methods[right[k]] for k in ("constructor", "getter", "setter"))
        prop = members[getter["asset"], right["owner"] + "::" + right["property"]]
        parameters = "Boolean" if right["args"] else ""
        if (ctor["signature"] != f"20 Void ({parameters}) genericArity=0" or
                ctor["name"] != right["type"] + "::.ctor" or
                getter["name"] != right["owner"] + "::get_" + right["property"] or
                setter["name"] != right["owner"] + "::set_" + right["property"] or
                getter["asset"] != setter["asset"] or
                set(prop["accessors"]) != {getter["token"], setter["token"]}):
            raise ValueError(f"Incorrect declaration mapping: {key}")
        links.append([{k: row[k] for k in ("asset", "name", "token", "signature")}
                      for row in (ctor, prop, getter, setter)])
    if len(seen) != 290:
        raise ValueError("Expected 290 settings observations")
    return links


if __name__ == "__main__":
    official, replacement, report, output = map(Path, sys.argv[1:])
    data = json.loads(report.read_bytes())
    links = compare(json.loads(official.read_bytes()), json.loads(replacement.read_bytes()), data["declarations"])
    output.write_text(json.dumps(dict(commit=data["commit"], references=data["references"], links=links),
                                 indent=2), encoding="utf-8")
