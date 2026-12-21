"""Project conservative tree group spheres onto both eyes' directional shadow maps."""
from pathlib import Path
import sys
import numpy as np


def read(root):
    with (root/'tree-splits.bin').open('rb') as stream:
        eye, origin = np.fromfile(stream,'<f4',6).reshape(2,3)
        n = int(np.fromfile(stream,'<i4',1)[0])
        matrices = np.fromfile(stream,'<f4',32*n).reshape(2,n,4,4)
        positions = np.fromfile(stream,'<f4').reshape(-1,3)
    if not np.allclose(matrices[:,:,3,:],[0,0,0,1]):
        raise ValueError("Expected directional orthographic shadows")
    print("eye",eye,"origin",origin,"positions",positions.min(0),positions.max(0))
    return eye,origin,matrices,positions


def coverage(eye, matrices, points, radius):
    dist = np.linalg.norm(points-eye,axis=1)
    print("distance min/median/max",np.percentile(dist,[0,50,100]).round(1))
    xy = matrices[:,:,:2,:3]
    centers = np.einsum('ecij,nj->ecni',xy,points)+matrices[:,:,:2,3][:,:,None,:]
    spread = np.linalg.norm(xy,axis=3)[:,:,None,:]*radius
    touches = (np.abs(centers) <= 1+spread).all(axis=-1)
    union = touches.any(axis=0)
    print("candidates by cascade left/right",touches.sum(axis=2))
    print("both eye union per cascade",union.sum(axis=1))
    print("possible shadow casters",union.any(axis=0).sum(),"of",len(points))
    return union.any(axis=0)


if __name__=='__main__':
    eye,origin,matrices,points=read(Path(sys.argv[1]))
    coverage(eye,matrices,points+origin,100)
