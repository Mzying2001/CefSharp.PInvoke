"""Embed the shared binding code without reading files in the sandbox."""
import json
from pathlib import Path
import sys

here = Path(__file__).parent
lock = json.loads((here.parents[2] / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
with Path(sys.argv[1]).open("w", encoding="utf-8") as stream:
    stream.write(f"constexpr int protocol = {lock['helperProtocolVersion']};\n")
    for variable, script in (("context", here / "context.js"), ("binding", here.parent / "binding.js")):
        stream.write(f'constexpr auto {variable}Script = uR"JS({script.read_text(encoding="utf-8")})JS";\n')
