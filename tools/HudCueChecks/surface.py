"""Estimate repeated opaque mesh slots. This does not observe native batching."""
import csv
from collections import Counter, defaultdict
from pathlib import Path
import sys


def analyze(root):
    if (root/'exit-code.txt').read_text().strip() != '0':
        raise ValueError('Expected completed survey')
    with (root/'surface.tsv').open() as f:
        print(next(f).strip())
        rows = list(csv.DictReader(f,delimiter='\t',quoting=csv.QUOTE_NONE))
    if not rows or any(None in row or None in row.values() for row in rows):
        raise ValueError('Empty or malformed snapshot')
    for name,include in [('level',lambda r: True),('either eye',lambda r:
            r['visible']=='True' and 'True' in (r['left'],r['right']))]:
        view = [r for r in rows if include(r)]
        opaque = [r for r in view if int(r['queue'])<=2500]
        nonstatic = [r for r in opaque if r['static']=='False']
        singles = list({(r['renderer'],r['sub'],r['mat']):r for r in nonstatic}.values())
        print(f"{name} repeated material on same renderer and submesh: {len(nonstatic)-len(singles)}")
        print(f'{name} opaque slots {len(opaque)}, static {len(opaque)-len(nonstatic)}, '
              f'transparent {len(view)-len(opaque)}, distinct nonstatic {len(singles)}')
        print('Layer 6 only',len([r for r in singles if r['layer']=='6']))
        print('Layers',Counter(r['layer'] for r in singles).most_common(10))
        print('Shaders',Counter(r['shader'] for r in singles).most_common(8))
        for label,items,keys in [
            ('loose',singles,('mesh','sub','mat')),
            ('compatible', [r for r in singles if r['block']=='False'],
             ('mesh','sub','mat','layer','state'))]:
            groups = defaultdict(list)
            for r in items:
                groups[tuple(r[k] for k in keys)].append(r)
            for flag in ('False','True'):
                repeat = [g for g in groups.values() if len(g)>1 and g[0]['instancing']==flag]
                n = sum(map(len,repeat))
                triangles = sum(len(g)*int(g[0]['triangles']) for g in repeat)
                total = sum(int(r['triangles']) for r in singles)
                print(f'{label} enabled={flag}: {n} slots in {len(repeat)} groups, '
                      f'ideal reduction {n-len(repeat)}, triangles {triangles}/{total}')
                if label=='compatible':
                    ground = [g for g in repeat if g[0]['layer']=='6']
                    print('  Layer 6 slots',sum(map(len,ground)), 'groups',len(ground),
                          'renderers',len({r['renderer'] for g in ground for r in g}))
                    print('  Layer 6 triangles',sum(int(r['triangles']) for g in ground for r in g),
                          'of',sum(int(r['triangles']) for r in singles if r['layer']=='6'))
                    for g in sorted(ground,key=len,reverse=True)[:6]:
                        print(len(g), g[0]['layer'], g[0]['name'], g[0]['material'], g[0]['shader'])


if __name__ == '__main__':
    analyze(Path(sys.argv[1]))
