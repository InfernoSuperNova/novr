"""Compare final stereo eyes in a frozen, reversible gameplay preview."""
import csv
import json
import sys
import uuid
from pathlib import Path

import numpy as np
from PIL import Image


def compare(root):
    modes = ('control','preview','repeat','restored')
    with (root/'stereo-preview.csv').open() as stream:
        rows = list(csv.DictReader(stream))
    masked_test = any(row['mode']=='unmasked' for row in rows)
    order = ('control','preview','unmasked','repeat','restored') if masked_test else modes
    if (root/'exit-code.txt').read_text().strip() != '0' or len(rows) != 3*len(order):
        raise ValueError('Incomplete run')
    size = int(rows[0]['width']), int(rows[0]['height'])
    last = -1
    for i,row in enumerate(rows):
        active = row['mode'] in ('preview','repeat','unmasked')
        if (row['mode'] != order[i//3] or int(row['view']) != i%3 or int(row['frame']) <= last or
                (int(row['width']),int(row['height'])) != size or
                any(not (0<int(row[k])<558 if active else int(row[k])==0) for k in ('far','reduced'))):
            raise ValueError(f'Unexpected survey state {row}')
        last = int(row['frame'])

    files = {}
    def load(mode,view,eye):
        path, = root.glob(f'combined-{mode}-{view}-eye{eye}-*.png')
        files[f'{mode}-{view}-{eye}'] = path.name
        with Image.open(path) as image:
            if image.size != size:
                raise ValueError(f'Unexpected size in {path}')
            rgb = np.asarray(image.convert('RGB'),dtype=np.int16)
        if rgb.std()<1:
            raise ValueError(f'Blank eye {path}')
        return rgb

    print('Peak channel change out of 255. Coordinates use upright D3D11 eyes.')
    targets = {}
    for view in range(3):
        left = None
        for eye in (0,1):
            a,b,c,d = (load(mode,view,eye) for mode in modes)
            if eye == 0:
                left = b
            elif np.array_equal(left,b):
                raise ValueError('Identical stereo views')
            delta = lambda x,y: np.max(np.abs(x-y),axis=2)
            direct = delta(a,b)
            noise = np.maximum(delta(a,d),delta(b,c))
            stable = (noise<=5) & (direct>5) & (delta(d,c)>5)
            # Find the region most in need of human review. Keep the full
            # frame for the reported counts, including incomplete edge tiles.
            h,w = stable.shape
            counts = np.add.reduceat(np.add.reduceat(stable[::-1],np.arange(0,h,128),axis=0),
                                     np.arange(0,w,128),axis=1)
            y,x = np.unravel_index(counts.argmax(),counts.shape)
            targets[f'{view}-{eye}'] = [int(x*128+64),int(y*128+64)]
            print(f'view {view} eye {eye} p99 {np.percentile(direct,99):.1f}, >5 {np.mean(direct>5):.3%}, '
                  f'repeat >5 {np.mean(noise>5):.3%}, persistent >5 {stable.mean():.3%}, '
                  f'persistent >20 {(stable & (direct>20)).sum()}, busiest 128px block {x*128},{y*128} n={counts.max()}')
            if masked_test:
                off = load('unmasked',view,eye)
                masked = np.minimum(delta(b,off),delta(c,off))
                for limit in (5,20):
                    hit = stable & (direct>limit)
                    restored = hit & (delta(a,off)<=5) & (masked>limit)
                    print(f'  >{limit} change reverted without coverage {restored.sum()}/{hit.sum()}')
                    if limit==20 and restored.any():
                        ys,xs = np.where(restored[::-1])
                        target = np.argmax(direct[::-1][ys,xs])
                        targets[f'{view}-{eye}'] = [int(xs[target]),int(ys[target])]
    if masked_test:
        report = root/f'stereo-review-{uuid.uuid4().hex}.html'
        data = json.dumps(dict(files=files,targets=targets,size=size)).replace('<',r'\u003c')
        template = Path(__file__).with_suffix('.html').read_text()
        report.write_text(template.replace('/*DATA*/null',data))
        print(report.resolve())


if __name__ == '__main__':
    compare(Path(sys.argv[1]))
