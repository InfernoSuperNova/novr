"""Render static Fighter1 HUD layers from Nuclear Option 0.35. Requires UnityPy 1.25 and Pillow."""
import argparse
import io
import math
import struct
import uuid
from pathlib import Path

import UnityPy
from UnityPy.classes import PPtr
from PIL import Image, ImageDraw, ImageFont, ImageChops

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--data', type=Path, default=Path.home()/'.steam/steam/steamapps/common/Nuclear Option/NuclearOption_Data')
parser.add_argument('--out', type=Path, default=Path('build-output/hud'))
parser.add_argument('--fov', type=float, default=60, help='Vertical FOV for both projected views')
args = parser.parse_args()
if not 10 <= args.fov <= 150:
    parser.error('FOV must be between 10 and 150')
out = args.out / uuid.uuid4().hex
out.mkdir(parents=True)
scene = UnityPy.load(str(args.data/'level2')).file
resources = UnityPy.load(str(args.data/'resources.assets')).file
W, H = 1920, 1080
focal = H / (2 * math.tan(math.radians(args.fov / 2)))
green = (128, 255, 131, 255)


def root(file, name):
    obj = next(o for o in file.objects.values() if o.type.name == 'GameObject' and o.peek_name() == name)
    return obj.read().m_Component[0].component.read()


fonts = {o.peek_name(): bytes(o.read().m_FontData) for o in resources.objects.values() if o.type.name == 'Font'}


def ptr(obj, data, offset):
    file, path = struct.unpack_from('<iq', data, offset)
    if path:
        return PPtr(m_FileID=file, m_PathID=path, assetsfile=obj.assets_file).deref()


def rgba(values):
    return tuple(max(0, min(255, round(v*255))) for v in values)


def paint(im, x, y, width, height, color, uv=(0, 0, 1, 1), fill=1, additive=False):
    u, v, du, dv = uv
    im = im.convert('RGBA')
    box = (u, 1-v-dv, u+du, 1-v)
    im = im.crop(tuple(round(a*b) for a, b in zip(box, im.size*2)))
    if width < 0:
        im = im.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
    size = max(1, round(abs(width))), max(1, round(abs(height)))
    im = im.resize(size, Image.Resampling.LANCZOS)
    if physical or additive:
        im.putalpha(ImageChops.multiply(im.getchannel('A'), im.convert('L')))
    im = ImageChops.multiply(im, Image.new('RGBA', size, color))
    if fill < 1:
        im.paste((0, 0, 0, 0), (0, 0, size[0], round(size[1]*(1-fill))))
    layer.alpha_composite(im, (round(W/2+x-size[0]/2), round(H/2-y-size[1]/2)))


# Neutral flight snapshot. Dynamic markers, menus and warnings have no stable authored position.
values = {}
for names, value in [
    ('Airspeed AirspeedDisplay', '692km/h'), ('Altitude AbsAltText', '1240m'),
    ('radarAlt RadarAltText', 'R[910m]'), ('climbRate ClimbRateText', '+0m/s'),
    ('Bearing_Value BearingText', '225°'), ('AOA AoAReadout', '2.0°'),
    ('MachReading MachDisplay', '0.57'), ('GForceReading gForce', '1.0'),
    ('GMaxReading gMax', '[1.0]'), ('GameTimeValue GameTime_Value', '12:00'),
    ('OtherTimeValue OtherTime_Value', '00:04:12'),
    ('WeaponName weaponName', '27mm'), ('ammoCount WeaponAmmo', '180'),
    ('CounterName countermeasureName CounterMeasureName', 'IR Flares'),
    ('CounterAmmo countermeasureAmmo CounterMeasureQuantity', '24'),
    ('FuelLabelText fuelLabel', 'FUEL'), ('ThrottleLabelText throttleLabel', 'THROTTLE')]:
    values.update(dict.fromkeys(names.split(), value))
values['charge Label'] = 'CAPACITOR 90%'
values.update(GameTime_Label='Time', OtherTime_Label='Mission', AoALabel='AoA', MachLabel='M', GLabel='G', GameTimeLabel='Time', OtherTimeLabel='Mission')
bars = {'FuelBar': .65, 'ThrottleBar': .8, 'fuelbar': .65, 'throttlebar': .8}
images = set(bars) | set('CompassTape CompassIndex PitchLadderTape Waterline FlightPathMarker compass compassPoint pitchCompass waterline velocityVector FuelArc ThrottleArc fuelArc throttleArc TopRightPanel LowerLeftPanel PowerPanel chargeBarBackground weaponPanel countermeasuresBackground Background vector horizon'.split())
# Forward-facing pose. Read the same Physical3D anchors as the runtime.
layout = {t.m_GameObject.read().m_Name: (10*t.m_LocalPosition.x, 10*t.m_LocalPosition.y)
          for t in (c.read() for c in root(resources, 'Fighter1_PhysicalHUDExtras').m_Children)}
moves = {'TopRightPanel': (0, 0), 'PowerPanel': (98, -185),
         'weaponPanel': (layout['PhysicalWeaponIndicator'][0]+120, layout['PhysicalWeaponIndicator'][1]+45),
         'countermeasuresBackground': (layout['PhysicalCounterMeasureIndicator'][0]+70,
                                       layout['PhysicalCounterMeasureIndicator'][1]+45)}
gauges = {'Airspeed':'SpeedGauge','Altitude':'AltitudeGauge','Climbrate':'ClimbrateGauge',
          'AOA':'AoADisplay','MachDisplay':'MachIndicator','gForce':'GIndicator',
          'fuelArc':'FuelGauge','throttleArc':'ThrottleGauge_AB',
          'BearingObject':'Bearing','GameTimeObject':'GameTime','OtherTimeObject':'OtherTime'}
hidden = {'TopRightPanel', 'LowerLeftPanel', 'PowerPanel', 'chargeBarBackground'}


sprites = {o.peek_name(): o for o in resources.objects.values() if o.type.name == 'Sprite'}
icons = {'weaponimage': 'weaponIcon_27mm', 'countermeasuresimage': 'weaponicon_flares',
         'counterimage': 'weaponicon_flares'}


def minimap():
    # DynamicMap.Minimize reparents MapCanvas at HUDMapAnchor's pivot.
    background = root(scene, 'mapBackground')
    # The background extends 20 units beyond the RectMask2D.
    size = round(background.m_SizeDelta.x) - 20
    tile = Image.new('RGBA', (size, size), (0, 0, 0, 225))
    for child in background.m_Children:
        obj = child.read().m_GameObject.read()
        if obj.m_Name != 'mapImage':
            continue
        image = next(c.component.deref() for c in obj.m_Component if c.component.type.name == 'MonoBehaviour'
                     and c.component.deref().read(check_read=False).m_Script.read().m_ClassName == 'Image')
        terrain = ptr(image, image.get_raw_data(), 88).read().image.convert('RGBA')
        terrain = terrain.resize((900, 900), Image.Resampling.LANCZOS)
        edge = (900-size)//2
        terrain = terrain.crop((edge, edge, edge+size, edge+size))
        tile.alpha_composite(ImageChops.multiply(terrain, Image.new('RGBA', tile.size, (0,255,0,255))))
    # Illustrative centre position and heading, no live mission data.
    for name, width, tint in [('mapIcon_view', 100, (255,255,255,18)),
                              ('mapIcon_revoker', 22, green)]:
        icon = sprites[name].read().image.convert('RGBA').resize((width,width))
        edge = (size-width)//2
        tile.alpha_composite(ImageChops.multiply(icon, Image.new('RGBA', icon.size, tint)), (edge,edge))
    return tile


map_tile = minimap()


def render(t, parent, path=()):
    obj = t.m_GameObject.read()
    n = obj.m_Name
    if not obj.m_IsActive or n in ('RadialMenu', 'HUDOverlayCamera', 'IconLayer'):
        return
    # Forward view hides the redundant head-tracked readouts.
    if path == ('HMDCenter',) and n in ('Speed','Altitude','Bearing','ArtificialHorizon','TopPanel_Bearing'):
        return
    x, y, pw, ph, sx, sy = parent
    dx, dy = t.m_LocalPosition.x, t.m_LocalPosition.y
    w = h = 1
    px = py = .5
    if hasattr(t, 'm_AnchorMin'):
        lo, hi, p = t.m_AnchorMin, t.m_AnchorMax, t.m_Pivot
        px, py = p.x, p.y
        w = t.m_SizeDelta.x + pw*(hi.x-lo.x)
        h = t.m_SizeDelta.y + ph*(hi.y-lo.y)
        if physical:
            dx, dy = t.m_AnchoredPosition.x, t.m_AnchoredPosition.y
        else:
            dx = t.m_AnchoredPosition.x + pw*(lo.x + px*(hi.x-lo.x) - .5)
            dy = t.m_AnchoredPosition.y + ph*(lo.y + py*(hi.y-lo.y) - .5)
    ax, ay = t.m_LocalScale.x, t.m_LocalScale.y
    if vr and n in moves and (path == ('HMDCenter',) or path == ('HMDCenter','TopRightPanel')):
        dx, dy = moves[n]
        # localPosition starts at the parent pivot, whereas our frame uses its centre.
        if path[-1] == "TopRightPanel":
            dx += pw / 2
            dy += ph / 2
            ax = ay = .5
    if vr and n == 'LowerLeftPanel':
        ax = ay = .6
        dx, dy = -435-.6*168, -245-.6*198
    if vr and n == 'compass':
        dy = 310
    if vr and n == 'waterline':
        dy = 0
    if vr and n in gauges and path and path[0] == 'Fighter1_HUDExtras' and len(path) == 1:
        dx, dy = layout['Physical'+gauges[n]]
    if vr and n in ('speedGauge','AoAGauge','machIndicator','Gindicator','fuelGauge','throttleGauge_AB'):
        child = {'speedGauge':'Airspeed','AoAGauge':'AOA','machIndicator':'MachDisplay','Gindicator':'gForce',
                 'fuelGauge':'fuelArc','throttleGauge_AB':'throttleArc'}[n]
        point = next(c.read().m_AnchoredPosition for c in t.m_Children if c.read().m_GameObject.read().m_Name == child)
        gx, gy = layout['Physical'+gauges[child]]
        dx, dy = gx-point.x, gy-point.y
    x, y = x+dx*sx, y+dy*sy
    sx, sy = sx*ax, sy*ay
    cx, cy = x+(.5-px)*w*sx, y+(.5-py)*h*sy
    if n == 'HUDMapAnchor':
        paint(map_tile, x, y, map_tile.width*sx, map_tile.height*sy, (255,255,255,255))
    if n.lower() in icons:
        icon = sprites[icons[n.lower()]].read().image
        icon = icon.convert("RGBA")
        icon.putalpha(ImageChops.multiply(icon.getchannel("A"), icon.convert("L")))
        paint(icon, cx, cy, w*sx, h*sy, (0,255,0,255))
    if n in ('FlightPathMarker', 'velocityVector'):
        cx, cy = 0, -focal*math.tan(math.radians(2))
    for c in obj.m_Component:
        b = c.component.deref()
        if n in images and physical and b.type.name == 'MeshRenderer':
            mat = b.read().m_Materials[0].read().m_SavedProperties
            tex = dict(mat.m_TexEnvs).get('_BaseMap')
            if tex and tex.m_Texture.path_id:
                uv = tex.m_Offset.x, tex.m_Offset.y, tex.m_Scale.x, tex.m_Scale.y
                paint(tex.m_Texture.read().image, cx, cy, sx, sy, green, uv, bars.get(n, 1))
        if b.type.name != 'MonoBehaviour':
            continue
        script = b.read(check_read=False).m_Script.read().m_ClassName
        data = b.get_raw_data()
        # Unity player builds strip MonoBehaviour type trees. These offsets are for 0.35.
        if script in ('Image', 'RawImage') and n in images and not (vr and n in hidden):
            asset = ptr(b, data, 88)
            if not asset:
                continue
            im = asset.read().image
            color = rgba(struct.unpack_from('<4f', data, 44))
            uv = struct.unpack_from('<4f', data, 100) if script == 'RawImage' else (0,0,1,1)
            if vr and n == 'compass':
                for j in range(-3, 34):
                    angle = math.radians(3*j-45)
                    scale = focal / 1000 / math.cos(angle)
                    for span, bottom in [(1/120,0), (1/60,.5)]:
                        if bottom and j % 2:
                            continue
                        uv = ((j/120-span/2)%1, bottom, span, .5)
                        if j == 0:
                            # Join both halves of the atlas at 180 degrees.
                            both = Image.new('RGBA', (2*im.width, im.height))
                            both.paste(im)
                            both.paste(im, (im.width, 0))
                            uv = (.5-span/4, bottom, span/2, .5)
                        paint(both if j == 0 else im, focal*math.tan(angle), (304+bottom*64)*scale,
                              span*2048*scale/math.cos(angle), 32*scale, color, uv)
            elif vr and n == 'pitchCompass':
                for i in range(-5, 6):
                    angle = math.radians(5*i)
                    paint(im, 0, focal*math.tan(angle), w*sx*.8/math.cos(angle),
                          h*sy*.8/uv[3]/36/math.cos(angle)**2, color, (0,.5+(i-.5)/36,1,1/36))
            else:
                paint(im, cx, cy, w*sx, h*sy, color, uv, bars.get(n, 1),
                      additive=vr and n in ('throttleArc','throttlebar','fuelArc','fuelbar'))
        if script in ('TextMeshPro', 'TextMeshProUGUI') and (n in values or n == 'Label'):
            length = struct.unpack_from('<I', data, 88)[0]
            offset = 96 + ((length+3)//4)*4
            font = ptr(b, data, offset).peek_name().lower()
            face = next((key for key in ('regular_cozy','regular_comfortable') if key[8:] in font), 'regular')
            size = struct.unpack_from('<f', data, offset+188)[0] * abs(sy) / (10 if physical else 1)
            if not 1 <= size <= 150:
                raise ValueError((n, size))
            align = struct.unpack_from('<i', data, offset+216)[0]
            anchor, pos = {1:('lm',cx-w*sx/2),4:('rm',cx+w*sx/2)}.get(align, ('mm',cx))
            ImageDraw.Draw(layer).text((W/2+pos,H/2-cy), values.get(n, data[92:92+length].decode()), green,
                font=ImageFont.truetype(io.BytesIO(fonts[face]), round(size)), anchor=anchor)
    for child in t.m_Children:
        render(child.read(), (cx, cy, w, h, sx, sy), path+(n,))


for mode in ('physical', 'legacy', 'novr'):
    physical, vr = mode == 'physical', mode == 'novr'
    scale = focal/100 if physical else focal/1000 if vr else 1
    frame = (0, 0, W, H, scale, scale)
    layer = Image.new('RGBA', (W,H))
    for child in root(scene, 'HUDRenderer' if physical else 'HUDCanvas').m_Children:
        render(child.read(), frame)
    render(root(resources, 'Fighter1_'+('Physical' if physical else '')+'HUDExtras'), frame)
    layer.save(out/(mode+'-alpha.png'))
    preview = Image.new('RGB', layer.size, '#10202a')
    preview.paste(layer, mask=layer.getchannel('A'))
    preview.save(out/(mode+'.png'))
print(out.resolve())
