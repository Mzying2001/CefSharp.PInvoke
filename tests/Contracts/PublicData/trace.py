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
records = defaultdict(list)
load_errors = {}
property_records = {}
accessor_records = {}
operations = {}
for number, sample in enumerate(samples):
    if sample['status'] == 'load failure':
        if (sample['type'] != 'CefSharp.WinForms.ChromiumWebBrowserDesigner'
                or 'Microsoft.DotNet.DesignTools.Server' not in sample['error']):
            raise ValueError(sample)
        load_errors[sample['file'], sample['type']] = number
        continue
    name = sample['type']
    if sample['status'] == 'enum':
        key = sample['file'], 'field', name + '::' + sample['field']
        sample_links[key] = 'enum numeric round trip'
        records[key].append(number)
    elif sample['status'] == 'sample':
        key = sample['file'], 'type', name
        sample_links[key] = 'JSON round trip'
        constructor = sample['file'] + '/' + sample['constructor']
        if constructor in operations or methods[constructor]['name'] != name + '::.ctor':
            raise ValueError(constructor)
        operations[constructor] = dict(operation='construct', record=f'roundtrip.json#/{number}')
        for prop in sample['properties']:
            full = sample['type'] + '::' + prop['name']
            prop_key = sample['file'], full
            if prop_key in property_records or sample['sample'][prop['key']] != sample['first'][prop['key']]:
                raise ValueError(full)
            evidence = dict(record=f'roundtrip.json#/{number}', key=prop['key'])
            property_records[prop_key] = evidence
            for operation in ('getter', 'setter'):
                if not prop[operation]:
                    continue
                method = sample['file'] + '/' + prop[operation]
                expected = sample['type'] + '::' + operation[:3] + '_' + prop['name']
                if method in accessor_records or methods[method]['name'] != expected:
                    raise ValueError(method)
                accessor_records[method] = dict(evidence, operation=operation)
        records[key].append(number)
protocol_links = set()
for number, operation in enumerate(protocol):
    if 'method' in operation:
        key = 'CefSharp.Core/' + operation['token']
        if methods[key]['name'].split('::')[0] != operation['type']:
            raise ValueError(operation)
        protocol_links.add(key)
        records[key].append(number)
    else:
        key = 'CefSharp.Core', 'event', operation['type'] + '::' + operation['eventName']
        sample_links[key] = 'client subscription'
        for action in ('add', 'remove'):
            accessor = 'CefSharp.Core/' + operation[action]
            expected = operation['type'] + '::' + action + '_' + operation['eventName']
            if accessor in operations or methods[accessor]['name'] != expected:
                raise ValueError(accessor)
            operations[accessor] = dict(operation=action, record=f'protocol.json#/{number}')
        records[key].append(number)
summary = defaultdict(Counter)
rows = []
for d in declarations['members']:
    item = '[' + Path(d['asset']).stem + ']' + d['name'] + '|' + d['signature']
    row = {key:d[key] for key in ['asset','token','name','kind','group','signature','referenceSha256']}
    if d['kind'] != 'method':
        state = 'non-method'
    elif len(index[item]) != 1:
        state = 'signature pending'
    else:
        key = index[item][0]
        row['implementation'] = key
        if key in operations:
            row['invocation'] = operations.pop(key)
        if key in paths:
            state = 'runtime declaration' if len(paths[key]) == 1 else 'possible runtime path'
            row['path'] = [x + ' ' + methods[x]['name'] for x in paths[key]]
        else:
            state = 'no path observed'
    key = Path(d['asset']).stem, d['kind'], d['name']
    failed = load_errors.get((key[0], d['name'].split('::')[0]))
    if failed is not None:
        row['loadFailure'] = 'roundtrip.json#/' + str(failed)
    link = sample_links.get(key)
    if row.get('implementation') in protocol_links:
        key = row['implementation']
        link = 'client dispatch'
    if link:
        row['sample'] = link
        file = 'protocol.json' if link.startswith('client ') else 'roundtrip.json'
        row['records'] = [f'{file}#/{number}' for number in records[key]]
        if len(row['records']) != (2 if link == 'client dispatch' else 1):
            raise ValueError(row['records'])
    if d['kind'] == 'property' and (key[0], d['name']) in property_records:
        row['serialization'] = property_records[key[0], d['name']]
    if row.get('implementation') in accessor_records:
        row['serialization'] = accessor_records[row['implementation']]
    row['static'] = state
    rows.append(row)
    summary[d['group']][state] += 1
if len(rows) != len(declarations['members']) or unresolved:
    raise ValueError(f'Incomplete public call graph: {sorted(unresolved)}')
by_token = {(row['asset'], row['token']): row for row in rows}
for declaration in declarations['members']:
    row = by_token[declaration['asset'], declaration['token']]
    if row['kind'] != 'property' or 'serialization' not in row:
        continue
    accessors = declaration['accessors']
    observed = []
    for token in accessors:
        method = by_token[row['asset'], token]
        if 'serialization' in method:
            sample = method['serialization']
            if any(sample[k] != row['serialization'][k] for k in ('key', 'record')):
                raise ValueError(method)
            observed.append(token)
    row['serialization'] = dict(row['serialization'], observed=observed, complete=observed == accessors)
if sum('serialization' in row for row in rows) != len(property_records) + len(accessor_records):
    raise ValueError('Unmatched serialization property or accessor')
if operations:
    raise ValueError(sorted(operations))
linked = Counter(row['sample'] for row in rows if 'sample' in row)
print(linked)
if sum(linked.values()) != len(sample_links) + len(protocol_links):
    raise ValueError(f'Missing public sample links: {linked}')
print(json.dumps(summary, indent=1))
print(len(unresolved), 'unmatched IL targets')
findings = json.loads((here.parent / 'runtime-findings.json').read_text(encoding='utf-8-sig'))
(here/'paths.json').write_text(json.dumps(dict(commit=findings['commit'], rid=findings['rid'], hashes=graph['hashes'], summary=summary,
    unmatched=sorted(unresolved), declarations=rows), indent=2))
