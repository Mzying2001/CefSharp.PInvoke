from collections import defaultdict, deque, Counter
import hashlib
import json
import sys
from pathlib import Path

here = Path(sys.argv[1])
profile = Path(sys.argv[2])
graph = json.loads((here / 'graph.json').read_text())
declarations = json.loads((here.parent / 'member-inventory.json').read_text())
assets = json.loads((profile / 'api.json').read_text(encoding='utf-8-sig'))['assemblies']
for a in assets:
    asset = a['asset']
    if asset['role'] == 'implementation':
        if graph['hashes'][Path(asset['path']).stem] != asset['sha256']:
            raise ValueError(asset['path'])
samples = json.loads((here / 'roundtrip.json').read_text(encoding='utf-8'))


def sample_hash(rows):
    values = sorted((r['file'], r['type'], r.get('field', ''), r.get('encoded', ''), r.get('sample'))
                    for r in rows if r['status'] in ('enum', 'sample'))
    return hashlib.sha256(json.dumps(values, sort_keys=True).encode()).hexdigest()


# Lock the named enum values and sample inputs independently of reflection order.
counts = Counter(row['status'] for row in samples)
print(counts)
if counts['review'] or sample_hash(samples) != 'f2144acf606e4956d76b88845c486394bb2aedacdd66406871fb63f4d39b972d':
    raise ValueError(f'Unexpected serialization results: {counts}')
protocol = json.loads((here / 'protocol.json').read_text(encoding='utf-8'))
operations = Counter((row['type'], row.get('method', row.get('eventName')), row.get('omit')) for row in protocol)
if len(operations) != 1492 or len(protocol) != len(operations):
    raise ValueError('Duplicate or missing DevTools protocol samples')
for owner, name, omit in operations:
    if omit is not None and not operations[owner, name, not omit]:
        raise ValueError(f'Incomplete DevTools argument coverage for {owner}.{name}')

index = defaultdict(list)
methods = {}
reverse = defaultdict(set)
paths = {}
for m in graph['methods']:
    key = m['file'] + '/' + m['token']
    methods[key] = m
    index['[' + m['file'] + ']' + m['name'] + '|' + m['signature']].append(key)
    index[m['file'] + '/state:' + m['name']].append(key)
    if m['file'] == 'CefSharp.Core.Runtime':
        paths[key] = [key]
unresolved = set()
for key, m in methods.items():
    for edge in m['edges']:
        if edge.startswith('[CefSharp]CefSharp.IRequestHandler::OnSelectClientCertificate|'):
            edge = edge.replace('[System.Security.Cryptography]System.Security.Cryptography.X509Certificates.X509Certificate2Collection',
                                '[System.Security.Cryptography.X509Certificates]System.Security.Cryptography.X509Certificates.X509Certificate2Collection')
        if edge.startswith('state:'):
            edge = m['file'] + '/' + edge
        if edge in methods:
            reverse[edge].add(key)
        elif len(index[edge]) == 1:
            reverse[index[edge][0]].add(key)
        else:
            unresolved.add(edge)
for d in declarations['members']:
    if d['kind'] != 'method':
        continue
    item = '[' + Path(d['asset']).stem + ']' + d['name'] + '|' + d['signature']
    if len(index[item]) != 1:
        continue
    for impl in d['implementations']:
        file, name, token = impl.split('/')
        if file == 'CefSharp.Core.Runtime' and file + '/' + token in methods:
            if methods[file + '/' + token]['name'] != name:
                raise ValueError(impl)
            reverse[file + '/' + token].add(index[item][0])
queue = deque(paths)
while queue:
    node = queue.popleft()
    for caller in sorted(reverse[node]):
        if caller not in paths:
            paths[caller] = [caller] + paths[node]
            queue.append(caller)
# These links describe the observed operation only. They do not establish native behavior.
sample_links = {}
for sample in samples:
    name = sample['type']
    if sample['status'] == 'enum':
        sample_links[sample['file'], 'field', name + '::' + sample['field']] = 'enum numeric round trip'
    elif sample['status'] == 'sample':
        sample_links[sample['file'], 'type', name] = 'JSON round trip'
protocol_links = set()
for operation in protocol:
    if 'method' in operation:
        protocol_links.add('CefSharp.Core/' + operation['token'])
    else:
        sample_links['CefSharp.Core', 'event', operation['type'] + '::' + operation['eventName']] = 'client subscription'
summary = defaultdict(Counter)
rows = []
for d in declarations['members']:
    item = '[' + Path(d['asset']).stem + ']' + d['name'] + '|' + d['signature']
    row = {key:d[key] for key in ['asset','token','name','kind','group','signature']}
    if d['kind'] != 'method':
        state = 'non-method'
    elif len(index[item]) != 1:
        state = 'signature pending'
    else:
        key = index[item][0]
        row['implementation'] = key
        if key in paths:
            state = 'runtime declaration' if len(paths[key]) == 1 else 'possible runtime path'
            row['path'] = [x + ' ' + methods[x]['name'] for x in paths[key]]
        else:
            state = 'no path observed'
    link = sample_links.get((Path(d['asset']).stem, d['kind'], d['name']))
    if row.get('implementation') in protocol_links:
        link = 'client dispatch'
    if link:
        row['sample'] = link
    row['static'] = state
    rows.append(row)
    summary[d['group']][state] += 1
if len(rows) != len(declarations['members']) or unresolved:
    raise ValueError(f'Incomplete public call graph: {sorted(unresolved)}')
linked = Counter(row['sample'] for row in rows if 'sample' in row)
print(linked)
if sum(linked.values()) != len(sample_links) + len(protocol_links):
    raise ValueError(f'Missing public sample links: {linked}')
print(json.dumps(summary, indent=1))
print(len(unresolved), 'unmatched IL targets')
(here/'paths.json').write_text(json.dumps(dict(hashes=graph['hashes'], summary=summary,
    unmatched=sorted(unresolved), declarations=rows), indent=2))
