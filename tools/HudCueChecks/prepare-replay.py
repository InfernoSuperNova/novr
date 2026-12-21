"""Bake a fixed-rate cockpit path for the isolated mission-replay player."""
import argparse
from pathlib import Path
import numpy as np
from flight import samples, read_string

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('flight', type=Path)
parser.add_argument('output', type=Path)
parser.add_argument('--entry', type=float, default=76.172626733)
parser.add_argument('--exit', type=float, default=272.786283218)
args = parser.parse_args()
with args.flight.open('rb') as f:
    version, game, plane, mission, terrain = [read_string(f) for _ in range(5)]
    if version != 'NOVRflight1' or plane != 'UCAV1' or 'Inverno' not in mission:
        raise ValueError('Expected the Inverno Q-4D flight')
    a = np.array(list(samples(f)))
t = a[:, 2]
# Six seconds warmup, five before entry and fifteen after exit, plus filter padding.
times = args.entry - 11 + np.arange(-90,round((args.exit - args.entry + 26) * 90)+90) / 90
if times[0] < t[0] or times[-1] > t[-1] or np.diff(t[(t >= times[0]) & (t <= times[-1])]).max() > .05:
    raise ValueError('Missing flight samples')
def smooth(x, sigma):
    span = round(sigma * 90 * 4)
    weights = np.exp(-.5 * (np.arange(-span, span+1) / (90*sigma))**2)
    return np.array([np.convolve(np.pad(y, span, mode='edge'), weights/weights.sum(), 'valid') for y in x.T]).T

def sample(index, size, sigma=0):
    values = a[:, index:index+size].copy()
    if size == 4:
        values[1:] *= np.cumprod(np.where((values[1:]*values[:-1]).sum(1)<0,-1,1))[:,None]
    x = np.array([np.interp(times,t,v) for v in values.T]).T
    if sigma:
        x = smooth(x,sigma)
    return x / np.linalg.norm(x,axis=1)[:,None] if size == 4 else x

pos = sample(5,3,.012)
vel = smooth(np.gradient(pos,axis=0)*90,.14)
np.column_stack((pos,sample(8,4,.014),vel,sample(12,3,.012),sample(15,4,.014),
                 sample(26,3,.075),sample(29,4,.065)))[90:-90].astype('<f4').tofile(args.output)
