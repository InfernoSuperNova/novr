"""Visualize the ray budget from raw linear HDR cloud buffer samples."""
from edges import extent, footprint, linear, load, PHASE, X, Y
import sys, uuid
import numpy as np
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

out=Path(sys.argv[2])/('overcast-'+uuid.uuid4().hex)
out.mkdir()
def evaluate(root):
    _,images=load(root)
    frame=5
    capture=images[frame,0]
    ref=capture['rgba'].astype('f')
    z=capture['depth']
    x,y=PHASE[frame%4]
    x+=2*((frame//4)%2)
    y+=2*(frame//8)
    a=ref[y::4,x::4]
    fp=footprint((X-x)/4,(Y-y)/4,a.shape)
    base=linear(a,fp)
    ix=np.clip(np.floor((X-x)/4+.5).astype(int),0,a.shape[1]-1)
    iy=np.clip(np.floor((Y-y)/4+.5).astype(int),0,a.shape[0]-1)
    score=np.maximum(extent(a[...,3]),extent(a[...,:3]@np.array([.2126,.7152,.0722],dtype='f')))
    mask=(score[iy,ix]>.2)|(extent((z==0).astype('f'))>0)
    mask[y::4,x::4]=False
    hybrid=np.where(mask[...,None],ref,base)
    def plot(v):
        # Scene is not captured. Use an identical synthetic sky for each linear cloud buffer.
        sky=np.array([.095,.244,.46])+(1-Y[...,None]/759)*np.array([.7,.75,.83])
        hdr=v[...,:3]+(1-v[...,3:])*sky
        rgb=1-np.exp(-1.35*hdr)
        return np.round(rgb[::-1]*255).astype('uint8')
    layers=[plot(ref),plot(base),plot(hybrid)]
    overlay=layers[2]*.48
    overlay[mask[::-1]]=[255,166,71]
    layers.append(overlay.astype('uint8'))
    return layers, (a.shape[0]*a.shape[1]+mask.sum())/mask.size

layers, cost = evaluate(Path(sys.argv[1]))
broken, cost2 = evaluate(Path(sys.argv[3]))
for name,layer in zip(('stock','coarse','adaptive','extra'),layers):
    Image.fromarray(layer[:344]).save(out/(name+'.png'))
W,H=1236,1044
sheet=Image.new('RGB',(W,H),'#0e171f')
draw=ImageDraw.Draw(sheet)
def label(x,y,t,size=17,color='#ecf3f7',bold=False):
    f=ImageFont.truetype('/usr/share/fonts/TTF/DejaVuSans'+('-Bold' if bold else '')+'.ttf',size)
    draw.text((x,y),t,font=f,fill=color)
label(24,18,'Cloud detail    /    Overcast and broken sky',26,bold=True)
label(24,56,'Simulated left eye     •     3036 × 3036     •     Captured cloud layer over a common sky background',16,'#aabfcc')
for i,name in enumerate(['Stock','Coarse only  /  6.3%','Coarse + refinement']):
    x=24+400*i
    label(x,102,name,19,bold=True)

    for top,off in [(155,(535,35)),(410,(260,100)),(665,(165,124))]:
        a,b=off
        source = broken if top == 665 else layers
        sheet.paste(Image.fromarray(source[i][b:b+108,a:a+192]).resize((384,216),Image.Resampling.BILINEAR),(x,top))
label(24,130,f'Overcast interior    /    {cost:.1%} of stock rays after refinement',16,'#aabfcc')
label(24,385,'Overcast    /    Foreground silhouette in the cloud buffer',16,'#aabfcc')
label(24,640,f'Broken clouds    /    {cost2:.1%} of stock rays after refinement',16,'#aabfcc')
for x,src in [(24,layers),(424,broken)]:
    sheet.paste(Image.fromarray(src[3][:300]).resize((384,126),Image.Resampling.BILINEAR),(x,898))
label(824,903,'Refinement map',18,'#ffa647',True)
label(824,933,'Orange marks additional full-rate rays.',16)
label(824,963,'Ray counts cover the whole buffer.',16,'#aabfcc')
label(824,990,'Offline estimate   •   2× detail crops',16,'#aabfcc')
sheet.save(out/'comparison.png')
print(out/'comparison.png')
