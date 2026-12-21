"""Offline upper bound on selective cloud resampling, no full-rate data in classifier."""
import sys
from pathlib import Path
import numpy as np
from history import load, footprint, linear, X, Y, PHASE, N


def extent(v):
    padded = np.pad(v, 1, mode='edge')
    taps = [padded[y:y+len(v), x:x+v.shape[1]] for y in range(3) for x in range(3)]
    return np.maximum.reduce(taps) - np.minimum.reduce(taps)


def groups(mask, h, w):
    # A stock fragment pass can work in 2x2 pixel groups even for a single active ray.
    padded = np.pad(mask, ((0, -N%h),(0, -N%w)))
    hit = padded.reshape(padded.shape[0]//h,h,-1,w).any(axis=(1,3))
    return hit.repeat(h,0).repeat(w,1)[:N,:N]


def compare(root):
    _, images = load(root)
    totals = {}
    for eye in range(2):
        for frame, capture in enumerate(images[:,eye]):
            rgba = capture['rgba'].astype('f')
            z = capture['depth']
            alpha = rgba[...,3]
            if not np.isfinite(rgba).all() or not (alpha>.01).any():
                raise ValueError('Invalid cloud reference')
            sky = z == 0
            opaque = (alpha >= .99) & sky
            weights = np.array([.2126,.7152,.0722],dtype='f')
            for step in (2,4):
                x,y = PHASE[frame%4]
                if step == 4:
                    x += 2*((frame//4)%2)
                    y += 2*(frame//8)
                coarse = rgba[y::step,x::step]
                fp = footprint((X-x)/step,(Y-y)/step,coarse.shape)
                base = linear(coarse,fp)
                a = coarse[...,3]
                lum = coarse[...,:3] @ np.array([.2126,.7152,.0722],dtype='f')
                alpha_edge = extent(a)
                gradient = np.maximum(alpha_edge, extent(lum))
                brightness = np.abs((rgba[...,:3]-base[...,:3]) @ weights)
                # Use only coarse cloud rays plus existing full scene depth to request extra rays.
                ix = np.clip(np.floor((X-x)/step+.5).astype(int),0,a.shape[1]-1)
                iy = np.clip(np.floor((Y-y)/step+.5).astype(int),0,a.shape[0]-1)
                error = np.abs(alpha-base[...,3])
                active = (alpha>.01)|(base[...,3]>.01)
                bad = error>.1
                rim = (extent(alpha)>.1)&(z==0)
                depth_edge = extent((z==0).astype('f'))>0
                for threshold in (None,.05,.1,.2,.4,"alpha"):
                    score = alpha_edge if threshold == "alpha" else gradient
                    limit = .2 if threshold == "alpha" else threshold
                    mask = np.zeros_like(bad) if threshold is None else ((score[iy,ix]>limit)|depth_edge)
                    mask[y::step,x::step] = False
                    remain = ~mask
                    row = totals.setdefault((step,threshold),np.zeros(16))
                    row += [alpha.size, a.size+mask.sum(), a.size+groups(mask,2,2).sum(),
                            active.sum(), error[active&remain].sum(), (bad&remain).sum(),bad.sum(),
                            (bad&rim&remain).sum(), (bad&rim).sum(),rim.sum(),
                            opaque.sum(),brightness[opaque&remain].sum(), (opaque&mask).sum(),
                            a.size+groups(mask,4,8).sum(), sky.sum(), sky[y::step,x::step].sum()+(mask&sky).sum()]
    print('step  limit   rays    quad   8x4    sky rays  alpha MAE  >.10   sky rim fixed    opaque Y MAE  opaque refined')
    for (step,t), (n,r,q,count,e,b,total,rb,rt,_,o,l,m,w,s,sr) in totals.items():
        print(f'{step:4} {str(t):>6} {r/n:7.2%} {q/n:7.2%} {w/n:7.2%} {sr/s:7.2%} {e/count:9.5f} {b/count:7.3%} '
              f'{1-rb/rt if rt else float("nan"):12.2%} {l/o if o else float("nan"):13.6f} {m/o if o else 0:12.2%}')


if __name__ == '__main__':
    compare(Path(sys.argv[1]))
