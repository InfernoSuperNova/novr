"""Check resolved AO against the world depth and separate cockpit coverage captures."""
import csv
from pathlib import Path
import sys

import numpy as np


def samples(path):
    with path.open() as f:
        return list(csv.DictReader(f))


def measure(path, row):
    w,h = map(int,np.fromfile(path,'<i4',2))
    count = w*h
    a,b = float(row['a']),float(row['b'])
    active = row['ambient']=='True'
    if not (0<a<.01 and b>0 and w==h and w>0 and
            path.stat().st_size == 8+count*(8+int(active))):
        raise ValueError(f'Bad depth layout in {path}')
    depth = np.memmap(path,'<f4','r',8,(h,w))
    mask = np.memmap(path,'<f4','r',8+(4+int(active))*count,(h,w))
    for buffer in (depth,mask):
        if not (buffer.min()==0 and 0<buffer.max()<=1):
            raise ValueError(f'Expected nonempty reversed depth in {path}')
    z = b/(depth+a)
    covered = mask>0
    # Pixel centres cannot establish multisample coverage. Count near-edge
    # pixels separately using a one-texel guard on both sides of the mask.
    plus = np.pad(covered,1,mode='edge')
    interior = covered.copy()
    exterior = ~covered
    for i in range(3):
        for j in range(3):
            neighbour = plus[i:i+h,j:j+w]
            interior &= neighbour
            exterior &= ~neighbour
    near = z<10
    mid = (z>=10)&(z<=100)
    far = z>100
    if not (near.any() and far.any() and exterior.any() and interior.any()):
        raise ValueError(f'Missing near or far scene coverage in {path}')
    print(f"{row['time']}s eye {row['eye']} skip={row['skip']} mask {covered.mean():.2%}, "
          f"under 10 m {near.mean():.2%}, exposed {np.count_nonzero(near & exterior)}, "
          f"10–100 m {mid.sum()}, nearest beyond 10 m {z[~near].min():.2f} m")
    if active:
        ao = np.memmap(path,'u1','r',8+4*count,(h,w))
        if ao.max()!=255 or ao.min()==255:
            raise ValueError(f'Expected nonconstant R8 occlusion in {path}')
        strong = ao<250
        print('  AO below 250/255 by depth, interior / edge / exterior',
              [tuple(int((strong & region & part).sum()) for part in
                     (interior,~(interior|exterior),exterior)) for region in (near,mid,far)])


def check(root):
    rows = samples(root/'ao-depth.csv')
    flight = {row['frame']:row for row in samples(root/'inland.csv')}
    if (root/'exit-code.txt').read_text().strip()!='0' or len(rows)!=14:
        raise ValueError('Expected seven completed depth pairs')
    for i,time in enumerate((18.6,36.6,42.1,42.6,43.1,48.6,54.6)):
        pair = rows[2*i:2*i+2]
        if pair[0]['frame']!=pair[1]['frame']:
            raise ValueError('Mismatched eye frames')
        for eye,row in enumerate(pair):
            skip = flight[row['frame']]['skip']=='1'
            if (int(row['eye'])!=eye or int(row['sample'])!=i or
                    not 0<=float(row['time'])-time<.1 or row['skip']!=str(skip) or
                    row['ambient']!=str(not skip)):
                raise ValueError(f'Unexpected capture {row}')
            measure(root/f'ao-depth-{i}-{eye}.bin',row)


if __name__=='__main__':
    check(Path(sys.argv[1]))
