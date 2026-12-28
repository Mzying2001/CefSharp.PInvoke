"""Compare isolated OffScreen protocol calls without equating process-specific values."""

from hashlib import sha256
import json
from pathlib import Path
import sys


REJECTED = {
    "SmartCardEmulation.Enable": -32601, "SmartCardEmulation.Disable": -32601,
    "IndexedDB.RequestDatabaseNames": -32602, "CacheStorage.RequestCacheNames": -32602,
    "Storage.GetStorageKey": -32602, "DOM.HighlightNode": -32602,
    "BluetoothEmulation.Disable": -32601,
    "Network.GetResponseBody": -32000, "Storage.SetPrivateVerificationTokensTracking": -32000,
    **dict.fromkeys(("HeapProfiler.GetSamplingProfile", "Target.GetBrowserContexts", "SystemInfo.GetInfo",
                     "SystemInfo.GetProcessInfo", "Browser.GetWindowForTarget", "Browser.GetGlobalPrivacyControl",
                     "DOM.GetImplicitAnchorCandidates", "Storage.GetPrivateVerificationTokens",
                     "Storage.GetPrivateVerificationTokensIssuerConfigs", "CSS.TakeComputedStyleUpdates",
                     "FindInPage.FindNext", "FindInPage.FindPrev", "Extensions.GetExtensions",
                     "DOM.Focus", "Browser.GetBrowserCommandLine"), -32000)
}


def validate(sample):
    node = sample["node"]
    records = sample["records"]
    if node <= 0 or node != sample["modified"] or node != sample["removed"]:
        raise ValueError("DOM event node mismatch")
    if (len(records) != 316 or len({r["Id"] for r in records}) != len(records) or
            len({r["Browser"] for r in records}) != 1 or len({r["query"] for r in records}) != len(records)):
        raise ValueError("Missing or duplicate protocol calls")
    for r in records:
        query = r["query"]
        body = json.loads(r["Json"])
        if r["Id"] <= 0 or r["Browser"] <= 0 or not isinstance(body, dict):
            raise ValueError(query)
        if query in REJECTED:
            if r["Success"] or body.get("code") != REJECTED[query] or not body.get("message") or r["model"] or r["decoding"]:
                raise ValueError(query)
        elif query == "DOM.GetContentQuads":
            if not r["Success"] or r["decoding"] != "$.quads[0]" or r["model"] or len(body["quads"][0]) != 8:
                raise ValueError(query)
        elif not r["Success"] or r["decoding"] or not r["model"]:
            raise ValueError(query)
        expected = {
            "DOM.QuerySelector": {"nodeId": node}, "DOM.QuerySelectorAll": {"nodeIds": [node]},
            "DOM.GetAttributes": {"attributes": ["data-probe", "verified"]},
            "DOM.GetOuterHTML": {"outerHTML": "<main>test</main>"},
            "DOM.GetSearchResults": {"nodeIds": [node]},
            "CSS.CollectClassNames": {"classNames": ["fixture"]},
            "CSS.GetStyleSheetText": {"text": ".fixture { color: rgb(120, 30, 20); }"},
            "CSS.ResolveValues": {"results": ["42px"]},
            "Network.FetchSchemefulSite": {"schemefulSite": "https://example.invalid"},
            "CSS.GetLonghandProperties": {"longhandProperties": [
                {"name": "margin-" + side, "value": value}
                for side, value in zip(("top", "right", "bottom", "left"), ("1px", "2px", "1px", "2px"), strict=True)
            ]},
            "Runtime.Evaluate": {"result": {"type": "string", "value": "test"}},
            "Runtime.CallFunctionOn": {"result": {"type": "number", "value": 42, "description": "42"}},
        }
        if query == "DOM.GetNodeForLocation" and body.get("nodeId") != node:
            raise ValueError(query)
        if query == "Page.AddScriptToEvaluateOnNewDocument" and not body.get("identifier"):
            raise ValueError(query)
        if query == "Page.CreateIsolatedWorld" and body["executionContextId"] <= 0:
            raise ValueError(query)
        if query == "Runtime.GetProperties" and [(p["name"], p["value"]["value"]) for p in body["result"]] != [("answer", 42)]:
            raise ValueError(query)
        if query in expected and body != expected[query]:
            raise ValueError(query)
    if not (REJECTED.keys() | {"DOM.GetContentQuads"}) <= {r["query"] for r in records}:
        raise ValueError("Missing error path")
    return records


def compare(left, right, declarations):
    methods = {r["windows"].get("implementation"): r for r in declarations if r["kind"] == "method"}
    links = []
    for a, b in zip(validate(left), validate(right), strict=True):
        query = a["query"]
        if any(a[k] != b[k] for k in ("query", "type", "Name", "token", "Success", "decoding", "model")):
            raise ValueError(query)
        first, second = json.loads(a["Json"]), json.loads(b["Json"])
        if (not a["Success"] and first != second) or first.keys() != second.keys():
            raise ValueError(query)
        row = methods["CefSharp.Core/" + a["token"]]
        domain, operation = query.split(".")
        if (row["name"] != a["type"] + "::" + a["Name"] or a["Name"] != operation + "Async" or
                domain != a["type"].split(".")[-2] or row["behavior"] not in ("proxy only", "OffScreen protocol observed")):
            raise ValueError(query)
        outcome = "rejected" if not a["Success"] else "decode error" if a["decoding"] else "returned"
        links.append(dict(query=query, asset=row["asset"], token=row["token"], signature=row["signature"],
                          source=row["behavior"], official=a["Id"], replacement=b["Id"], outcome=outcome))
    return links


if __name__ == "__main__":
    folder, source = map(Path, sys.argv[1:])
    report = json.loads(source.read_bytes())
    files = [folder / f"live-{side}.json" for side in ("official", "replacement")]
    links = compare(*(json.loads(f.read_bytes()) for f in files), report["declarations"])
    digests = {f.name: sha256(f.read_bytes()).hexdigest() for f in [source, *files]}
    (folder / "live-links.json").write_text(json.dumps(dict(commit=report["commit"], inputs=digests,
                                                          links=links), indent=2), encoding="utf-8")
    print(len(links), "paired protocol calls")
