"""Check both eye captures and the exact change in the recorded XR camera stack."""
import argparse
import re
from pathlib import Path
from statistics import mean

import numpy as np
from PIL import Image


def check(condition, message):
    if not condition:
        raise ValueError(message)


def graph(root, mode):
    stack = []
    camera = None
    for line in (root / f"{mode}-graph.txt").read_text().splitlines():
        if line.startswith("Camera "):
            camera = line.split(" renderer=")[0][7:]
        if camera in ("NOVR Main Camera", "cockpitRenderer", "postProcessingRenderer"):
            stack.append((camera, line))
    return stack


def image(root, mode, eye):
    path, = root.glob(f"{mode}-eye{eye}-*.png")
    with Image.open(path) as capture:
        result = np.asarray(capture.convert("RGB"), dtype=np.int16)
    check(result.std() > 1, f"Empty view in {path}")
    return result


def review_pixels(delta, mode):
    y, x = np.nonzero(delta > 5)
    if not len(x):
        return
    h, w = delta.shape
    cols = (w + 63) // 64
    bins = np.bincount((y // 64) * cols + x // 64)
    by, bx = divmod(int(bins.argmax()), cols)
    print(f"    {mode} peak {delta.max()}/255, densest 64px block at "
          f"x={bx*64} y={by*64} in raw capture ({bins.max()} pixels)")


def pixel_result(failures, review):
    if failures and review:
        print("Visual review required. Above 5/255: " + ", ".join(failures))
    else:
        check(not failures, "Inspect changed pixels before accepting the trial: " + ", ".join(failures))


def terrain_views(root, review):
    lines = (root / "views.txt").read_text().splitlines()
    check(len(lines) == 15, "Incomplete terrain view series")
    placebo = "NOVR_TERRAIN_PLACEBO=1" in (root / "xr-policy.txt").read_text().splitlines()
    print("Untiled control only" if placebo else "Original versus tiled terrain")
    for label in ("left", "right", "aft"):
        for mode in ("reference", "skip", "skip2", "reference2", "hidden"):
            split = not placebo and mode.startswith("skip")
            expected = f"{label} {mode} split={split} "
            check(sum(line.startswith(expected) for line in lines) == 1,
                  f"Missing or unexpected terrain state for {label} {mode}")
    failures = []
    for label in ("left", "right", "aft"):
        for eye in (0, 1):
            def capture(mode):
                return image(root, f"{label}-{mode}", eye)

            a, b = capture("reference"), capture("reference2")
            print(f"{label} eye {eye} original repeat pixels over 5/255: "
                  f"{(np.abs(a-b).max(axis=2)>5).sum()}")
            low, high = np.minimum(a, b), np.maximum(a, b)
            def difference(mode):
                c = capture(mode)
                check(c.shape == a.shape, "Terrain dimensions changed")
                return np.maximum(low - c, c - high).max(axis=2)

            visible = difference("hidden") > 32
            fraction = visible.mean()
            print(f"{label} eye {eye} {a.shape[1]}x{a.shape[0]} control changed {fraction:.2%}")
            check(fraction >= .01, f"{label} eye {eye} insufficient terrain coverage")
            for mode in ("skip", "skip2"):
                delta = difference(mode)
                outside = delta > 5
                count = outside.sum()
                print(f"  {mode} max {delta.max()}/255, {count} outliers, "
                      f"{(outside & visible).sum()} in control mask")
                if count:
                    failures.append(f"{label} eye {eye} {mode} changed pixels")
                    if review:
                        review_pixels(delta, mode)
    pixel_result(failures, review)


def verify(root, review=False):
    check((root / "exit-code.txt").read_text().strip() == "0", "Benchmark failed")
    with (root / "Player.log").open(errors="replace") as log:
        for line in log:
            check("already executed during this frame" not in line and
                  "RenderPass: The dimensions or sample count" not in line and
                  "EndRenderPass: Not inside a Renderpass" not in line, line.strip())
    if (root / "views.txt").exists():
        return terrain_views(root, review)
    if (root / "marked-graph.txt").exists():
        before, marked = graph(root, "reference"), graph(root, "marked")
        def marker(entry):
            return entry[0] == "cockpitRenderer" and entry[1].startswith("NOVR Mark Cockpit Copy | color=_CameraOpaqueTexture ")
        indices = [i for i, entry in enumerate(marked) if marker(entry)]
        check(len(indices) == 2 and all(marked[i-1][1].startswith("Downsample Color") and
              marked[i+1][1].startswith("DrawObjectsPass") for i in indices), "Unexpected copy probe placement")
        check([e for e in marked if not marker(e)] == before == graph(root, "reference2"),
              "Unexpected graph change outside copy probe")
        for eye in (0, 1):
            a, b = image(root, "reference", eye), image(root, "reference2", eye)
            m = image(root, "marked", eye)
            stable = np.abs(a-b).max(axis=2) <= 5
            delta = np.minimum(np.abs(a-m), np.abs(b-m)).max(axis=2)
            print(f"Eye {eye} stable {stable.mean():.3%}, max {delta.max()}/255, "
                  f"changed >5/255 on {(stable & (delta > 5)).mean():.3%} of eye, "
                  f">32/255 on {(stable & (delta > 32)).mean():.3%}")
            check(stable.mean() > .95, "Unstable reference")
        return
    before, after = graph(root, "reference"), graph(root, "skip")
    trial, = [t for t in ("cloudquality", "worldcopy", "terrainpack", "terraindepth", "solartiles", "scenerytiles", "terraincache", "terrainfar", "terrainfilter", "terrainorder", "treeorder", "treedepth", "treelod", "treecasters", "treecard", "color", "decal", "post", "stack", "nearshadow", "hudcull", "allocation", "tiles", "ambient", "aoblur", "reconstruct", "depthformat", "occluders", "cockpitdepth", "cockpitalpha", "clearair", "cloudmask", "cloudrebuild", "cloudscale", "cloudsteps", "cloudspacing", "cloudstride") if (root / f"{t}-costs.txt").exists()]
    if trial == "cloudquality":
        world = "NOVR Main Camera"
        extra = {"NOVR Shared Sky", "NOVR Align Cloud Depth", "NOVR Reconstruct Clouds"}
        check([row for row in after if row[1] not in extra] == before,
              "Unexpected pass change during cloud comparison")
        traces = [i for i,(camera,line) in enumerate(after)
                  if camera == world and line.startswith("Volumetric Clouds Raymarch")]
        check(len(traces)==2 and all(after[i+1]==(world,"NOVR Reconstruct Clouds")
              and after[i+2][1].startswith("Volumetric Clouds Composite") for i in traces),
              "Unexpected cloud pass sequence")
        check(after[traces[1]-1] == (world,"NOVR Shared Sky"), "Missing right eye cloud mask")
    def check_world_copy(before):
        world = "NOVR Main Camera"
        expected = []
        swaps = 0
        for camera, line in before:
            if camera == world and line.startswith("Draw Depth Only |"):
                match = re.fullmatch(r"Draw Depth Only [|] depth=_CameraDepthTexture (\d+x\d+) D32_SFloat_S8_UInt None bindMS=False", line)
                check(match and before.count((camera, line)) == 2, "Unexpected original depth format")
                size = match[1]
                swaps += 1
                continue
            expected.append((camera, line))
            if camera == world and line.startswith("DrawObjectsPass |") and swaps > 0 and len(expected) >= 2 and expected[-2] == (world, "BeginXRRendering"):
                check("MSAA2x bindMS=True" in line, "Missing multisample world depth")
                expected.append((world, f"Copy Depth | color=_CameraDepthTexture {size} R32_SFloat None bindMS=False"))
        check(swaps == 2 and expected == after, "Expected depth copy directly after both opaque passes")
        check(sum(cam == world and line.startswith("Copy Depth |") for cam,line in after)==2, "Expected two world copies")
        check(sum(cam == world and line == "Blit SSAO" for cam,line in graph(root,"nearby")) == 2,
              "Proximity did not restore SSAO in both eyes")
    if trial == "worldcopy":
        check_world_copy(before)
    if trial == "terraincache":
        policy = (root / "xr-policy.txt").read_text().splitlines()
        cache = (root / "terrain-cache.txt").read_text()
        print(cache)
        check("Cached 16 maps" in (root/"Player.log").read_text(errors="replace")
              and int(re.search(r"filledMin=(\d+)",cache)[1]) > 0,
              "Incomplete terrain cache")
        outbound = "NOVR_TERRAIN_CROSSING=outbound" in policy
        if outbound or "NOVR_TERRAIN_CROSSING=1" in policy:
            crossing = (root / "terrain-crossing.txt").read_text()
            print(crossing)
            distance = float(re.search(r"distance=([0-9.]+)",crossing)[1])
            if outbound:
                check(10500 <= distance < 10600 and "visible=True retrace=True" in crossing and
                      "from=Shader Graphs/TerrainShader2 to=Universal Render Pipeline/Lit" in crossing,
                      "Unexpected outbound crossing")
            else:
                check(9900 < distance <= 10000 and
                      "from=Universal Render Pipeline/Lit to=Shader Graphs/TerrainShader2" in crossing,
                      "Unexpected inbound crossing")
            for eye in (0,1):
                a, b, c = (image(root,mode,eye) for mode in ("near","far","near2"))
                # The forward panel continues animating after pause.
                # The departure retraces the same visible approach tile.
                check(a.shape[:2] == (3036,3036), "Expected 3036 Inverno fixture")
                crop = np.s_[1280:1480,1650:2700]
                a,b,c = (v[crop] for v in (a,b,c))
                delta = np.maximum(np.minimum(a,c)-b,b-np.maximum(a,c)).max(axis=2)
                if outbound:
                    absent = image(root,"absent",eye)[crop]
                    # The distant hillside can have low contrast against fog.
                    # Use the same noise floor as the repeat check over the full crop.
                    visible = np.maximum(np.minimum(a,c)-absent,absent-np.maximum(a,c)).max(axis=2)>5
                    print(f"Eye {eye} hidden tile control {visible.sum()} pixels")
                    check(visible.sum() >= 1000, "No clear view of the departing tile")
                    print(f"Eye {eye} visible terrain mean and p95 change {delta[visible].mean():.2f}, "
                          f"{np.percentile(delta[visible],95):.0f}/255")
                changed = (delta>5).sum()
                drift = (np.abs(a-c).max(axis=-1)>5).sum()
                print(f"Eye {eye} terrain crop changes >5/255 {changed}, repeated near >5/255 {drift}")
                check(changed>0 and drift==0, "Could not verify a stable visible transition")
    if trial == "terrainfar":
        policy = (root / "xr-policy.txt").read_text().splitlines()
        mip = "NOVR_TERRAIN_MIPS=1" in policy
        baked = "NOVR_TERRAIN_BAKE=1" in policy
        mode = "baked" if baked else "mip" if mip else "Lit"
        info = (root / "terrain-material.txt").read_text()
        if baked:
            maps = re.findall(r"bake terrain_inland1_x([0-3]y[0-3]) pass=\d+ filled=(\d+)/4096", info)
            check(not mip and len(maps) == len(set(k for k,_ in maps)) == 16 and
                  all(0 < int(n) <= 4096 for _,n in maps), "Missing or empty colour bake")
            if "NOVR_BAKE_COMPACT=1" in policy:
                check(info.count("/4096 side=1024") == 16, "Expected compact terrain maps")
            if "NOVR_BAKE_BC1=1" in policy:
                costs = re.findall(r"BC1 terrain_inland1_x[0-3]y[0-3] ms=([0-9.]+)", info)
                check(len(costs) == 16 and info.count("/4096 side=2048") == 16,
                      "Missing full-size compressed terrain maps")
                print(f"BC1 readback and compression total {sum(map(float, costs)):.1f} ms")
            print("Baked 16 terrain maps, occupied texels per 64x64 mip",
                  min(int(n) for _,n in maps), "to", max(int(n) for _,n in maps))
        count = re.search(rf"distant {mode} tiles=(\d+)/(\d+)", info)
        copies = re.search(r"private filter copies=(\d+)", info)
        check(count and 0 < int(count[1]) < int(count[2]) and
              int(count[2]) == (558 if 'NOVR_INLAND=1' in policy else 576),
              "Unexpected distant terrain selection")
        check(copies and (int(copies[1]) >= 8 if mip else int(copies[1]) == 0),
              "Unexpected detail texture count")
        check("CopyTexture" not in (root / "Player.log").read_text(errors="replace"),
              "Check the player log for texture copy failures")
        print(count[0], copies[0])
    if trial == "treedepth":
        check(before == after, "Tree depth test changed the camera passes")
        shader, draws = (root / "tree-depth.txt").read_text().splitlines()
        count = int(draws.split("=")[1])
        check("instancing=True" in shader and "pass=-" not in shader and count > 0 and count % 2 == 0,
              "Missing tree depth draws")
        print(shader, draws)
    if trial == "treelod":
        check(before == after, "Tree LOD changed the camera passes")
        counts = (root / "tree-lod.txt").read_text().strip()
        m = re.fullmatch(r"visible=(\d+) near=(\d+) far=(\d+) indices=432/216", counts)
        check(m and int(m[1]) == int(m[2])+int(m[3]) and min(int(m[2]),int(m[3])) > 0,
              "Tree LOD lost instances")
        print(counts)
    if trial == "treecasters":
        check(before == after, "Tree shadow test changed the camera passes")
        counts = (root / "tree-casters.txt").read_text().strip()
        m = re.fullmatch(r"visible=(\d+) casters=(\d+)", counts)
        check(m and 0 < int(m[2]) < int(m[1]), "Missing reduced shadow list")
        print(counts)
    if trial == "treecard":
        check(before == after, "Tree mesh change modified the camera passes")
        rows = (root / "tree-card.txt").read_text().splitlines()
        print(rows[0])
        size = int(re.search(r"indices=432->(\d+)", rows[0])[1])
        check(size != 432 and len(rows) == 12, "Missing tree trial transitions")
        for row, trimmed in zip(rows[1:], [False,False,True,True,False,True,False,False,True,True,False]):
            check(row.startswith(f"trim={trimmed} indices={size if trimmed else 432} instances=")
                  and int(row.split("instances=")[1]) > 0, "Unexpected tree arguments")
    if trial in ("cloudsteps", "cloudspacing", "cloudstride"):
        rows = (root / "cloud-viewports.txt").read_text().splitlines()
        check(len(rows) == 10, "Incomplete cloud viewport log")
        for row, changed in zip(rows, [False, True, True, False, True, False, False, True, True, False]):
            steps = 384 if changed and trial == "cloudsteps" else 1024
            stride = 16 if changed and trial == "cloudstride" else 8
            spacing = 40 if changed and trial == "cloudspacing" else 30
            check(row == f"compact={changed} expected=(759, 759) actual=(759, 759) eyes=2 "
                  f"steps={steps} stride={stride} spacing={spacing}", f"Unexpected cloud inputs: {row}")
    direct = trial == "cloudmask" and "NOVR_CLOUD_MASK_DIRECT=1" in (root / "xr-policy.txt").read_text().splitlines()
    if trial == "cloudmask":
        indices = [i for i, (_, line) in enumerate(after) if line == "NOVR Copy Cloud Depth"]
        check(len(indices) == 2, "Expected one private depth copy per eye")
        for i in indices:
            check(after[i][0] == "NOVR Main Camera" and
                  after[i+1][1].startswith("NOVR Mask Cloud Depth | depth=NOVR Cloud Depth 3036x3036") and
                  after[i+2][1].startswith("Volumetric Clouds Raymarch") and
                  after[i+3][1].startswith("Volumetric Clouds Composite"), "Unexpected mask order")
        check([row for i, row in enumerate(after) if i not in indices and i-1 not in indices] == before,
              "Unexpected graph change during cloud coverage trial")
        if direct:
            expected = [(cam, line.replace("depth=NOVR Cloud Depth ", "depth=_CameraDepthTexture "))
                        for cam, line in after if line != "NOVR Copy Cloud Depth"]
            check(graph(root, "direct") == expected, "Unexpected in-place cloud depth graph")
        for eye in range(2):
            def clip(mode):
                raw = np.fromfile(root / mode / f"clip{eye}.bin", "<f4")
                check(np.isfinite(raw).all(), "Invalid depth or opacity")
                return raw[2:].reshape(759, 759, 2).transpose(2, 0, 1)
            z, alpha = clip("reference")
            masked, result = clip("skip")
            if direct:
                shared, opacity = clip("direct")
                print(f"Eye {eye} direct vs copy depth mismatches {(masked != shared).sum()}, "
                      f"opacity mismatches {(opacity != result).sum()}")
                check(np.array_equal(masked, shared) and np.array_equal(opacity, result),
                      "In-place mask changed cloud inputs or opacity")
                first, repeat = image(root, "skip", eye), image(root, "skip2", eye)
                for mode in ("direct", "direct2"):
                    c = image(root, mode, eye)
                    deviation = np.maximum(np.minimum(first,repeat)-c,c-np.maximum(first,repeat))
                    print(f"  {mode} vs copy max {deviation.max()}, pixels >5 {(deviation.max(axis=2)>5).sum()}")
            diff = masked > z
            check(diff.any() and not (masked < z).any(), "Reversed depth did not gain coverage monotonically")
            print(f"Eye {eye} shorter rays {diff.mean():.3%}, sky newly blocked "
                  f"{(diff & (z == 0)).mean():.3%}, opacity changed "
                  f"{(abs(alpha-result) > .001).mean():.3%}, "
                  f"mean opacity {alpha.mean():.6f} to {result.mean():.6f}")
    if trial == "cloudrebuild":
        report = (root / "rebuild.txt").read_text().splitlines()
        check(report[0].startswith("prepare=00000000"), "Native cloud pass did not initialize")
        matches = [re.fullmatch(r"recorded=(\d+) dispatched=(\d+) failure=", line) for line in report[1:] if line.startswith("recorded=")]
        check(matches and all(m and int(m[1]) > 0 and m[1] == m[2] for m in matches),
              "Cloud dispatch counts inconsistent")
        policy = (root / "xr-policy.txt").read_text().splitlines()
        if "NOVR_CLOUD_ADAPTIVE=1" in policy:
            expected = []
            for camera, line in before:
                expected.append((camera, line))
                if line.startswith("Volumetric Clouds Raymarch"):
                    expected.extend([(camera, "NOVR Cloud Edges"), (camera, line),
                                     (camera, "NOVR Reconstruct Clouds")])
            check(after == expected and len(after) == len(before)+6, "Unexpected adaptive pass order")
            count, = [int(line.split("=")[1]) for line in report if line.startswith("classifications=")]
            check(count*2 == int(matches[0][1]) and "shared=0" in report,
                  "Adaptive dispatch or eye count mismatch")
            for eye in range(2):
                a, b = [np.fromfile(root / mode / f"clip{eye}.bin", dtype="<f4")[2:].reshape(759,759,2)
                        for mode in ("reference", "skip")]
                check(np.array_equal(a[...,0],b[...,0]), f"Eye {eye} scene depth changed")
                error = np.abs(a[...,1]-b[...,1])
                active = (a[...,1]>.01)|(b[...,1]>.01)
                check(active.any(), "No active clouds")
                print(f"Eye {eye} active opacity MAE {error[active].mean():.6f}, "
                      f"p99 {np.quantile(error[active],.99):.6f}, >0.1 {(error[active]>.1).mean():.3%}")
        elif "NOVR_CLOUD_SHARE=1" in policy:
            shared = [int(line.split("=")[1]) for line in report if line.startswith("shared=")]
            check(len(shared) == 1 and shared[0] > 0, "No shared cloud views")
            traces = [i for i, (camera, line) in enumerate(before)
                      if camera == "NOVR Main Camera" and line.startswith("Volumetric Clouds Raymarch")]
            check(len(traces) == 2 and all(before[i+1][1] == "NOVR Reconstruct Clouds" and
                  before[i+2][1].startswith("Volumetric Clouds Composite") for i in traces),
                  "Expected two optimized reference traces")
            i = traces[1]
            masked = ("NOVR Main Camera", "NOVR Shared Sky") in after
            direct_depth = "NOVR_CLOUD_DIRECT=1" in (root / "xr-policy.txt").read_text().splitlines()
            if direct_depth:
                check(masked and before == after and before[i-1] == ("NOVR Main Camera", "NOVR Shared Sky"),
                      "Direct depth changed the rendering sequence")
                counts, = [re.fullmatch(r"direct=(\d+) expected=(\d+) views=(\d+)", line)
                           for line in report if line.startswith("direct=")]
                check(counts and counts[1] == counts[2] and 0 < int(counts[1]) < int(matches[0][1])
                      and 0 < int(counts[3]) <= 16, "Missing staged or direct depth dispatches")
                print(counts[0])
            elif masked:
                check(before[:i] + [("NOVR Main Camera", "NOVR Shared Sky")] + before[i:] == after,
                      "Expected only a shared-sky mask before the right trace")
            else:
                check(before[:i] + before[i+2:] == after, "Expected only second trace and rebuild removed")
            def clip(mode, eye):
                data = np.fromfile(root / mode / f"clip{eye}.bin", dtype="<f4")
                size = int(next(line.split("=")[1] for line in (root/"xr-policy.txt").read_text().splitlines()
                                if line.startswith("NOVR_SIMULATED_EYE_SIZE="))) // 4
                return data[2:].reshape(size, size, 2)
            left, right = (clip("skip", eye) for eye in range(2))
            check(np.array_equal(left[..., 1], right[..., 1]) != masked,
                  "Unexpected stereo opacity equality for sharing mode")
            check(np.any(left[..., 0] != right[..., 0]), "Expected different eye depths")
            for eye, view in enumerate((left, right)):
                check(np.array_equal(view[..., 0], clip("reference", eye)[..., 0]),
                      f"Depth changed in eye {eye}")
            holes = (left[..., 0] > 0) & (right[..., 0] == 0)
            lost = clip("reference", 1)[..., 1] - right[..., 1]
            check(holes.any(), "Missing right-only sky control")
            print(f"Right-only sky {holes.sum()} texels, opacity loss >0.05 {(holes & (lost > .05)).sum()}")
            if masked:
                check(not (holes & (lost > .05)).any(), "Shared sky lost cloud at right-eye silhouettes")
                for eye, view in enumerate((left, right)):
                    error = np.abs(clip("reference", eye)[..., 1] - view[..., 1])
                    print(f"Eye {eye} cloud alpha max {error.max():.6f}, p99 {np.percentile(error,99):.6f}")
        else:
            expected = []
            for camera, line in before:
                if line.startswith("Volumetric Clouds Composite"):
                    check(expected[-1][1].startswith("Volumetric Clouds Raymarch"), "Unexpected source pass")
                    expected.append((camera, "NOVR Reconstruct Clouds"))
                expected.append((camera, line))
            check(expected == after and len(after) == len(before)+2, "Unexpected reconstructed stereo graph")
    if trial == "cockpitalpha":
        rgb, rgba = "B10G11R11_UFloatPack32", "R16G16B16A16_SFloat"
        for name in ("NOVR Main Camera", "cockpitRenderer"):
            check(sum(c == name and line.startswith("DrawObjectsPass") and rgb in line
                      for c, line in before) == 4, f"Unexpected {name} reference targets")
        check([(c, line.replace(rgb, rgba)) for c, line in before] == after,
              "Unexpected change beyond HDR format")
    if trial == "cockpitdepth":
        def cockpit_copy(entry):
            return entry[0] == "cockpitRenderer" and entry[1].startswith("Copy Depth | color=_CameraDepthTexture ")
        check(sum(map(cockpit_copy, before)) == 2 and [e for e in before if not cockpit_copy(e)] == after,
              "Expected only the two cockpit depth copies to disappear")
        check(graph(root, "explicit") == before, "Explicit cockpit depth request changed the reference graph")
    if trial == "clearair":
        expected = []
        for camera, line in before:
            if camera == "NOVR Main Camera":
                if line == "Blit SSAO":
                    continue
                if line.startswith("DepthNormalOnlyPass |"):
                    line = "Draw Depth Only | depth=" + line.split(" | depth=")[1]
            expected.append((camera, line))
        check(before.count(("NOVR Main Camera", "Blit SSAO")) == 2, "Missing world SSAO")
        if "ground fixture" in (root / "result.txt").read_text():
            check(before == after, "Changed ground rendering")
        else:
            policy = (root / "xr-policy.txt").read_text().splitlines() if (root / "xr-policy.txt").exists() else []
            if ("NOVR_LOW_SEA=vertical" in policy or "NOVR_LOW_INLAND=bounds" in policy) and "NOVR_WORLD_COPY=1" in policy:
                check(before == graph(root, "nearby"), "Low flight reference must match restored AO")
                check_world_copy(expected)
            else:
                check(sum(line.startswith("Draw Depth Only |") for cam, line in expected
                          if cam == "NOVR Main Camera") == 2 and after == expected, "Unexpected clear-air graph")
            if (root / "nearby-graph.txt").exists():
                check(graph(root, "nearby") == before and graph(root, "clear-air") == after,
                      "Proximity test changed unrelated passes")
    if trial == "depthformat":
        expected = [(camera, line.replace("D32_SFloat_S8_UInt", "D32_SFloat")
                     if camera == "NOVR Main Camera" and line.startswith("DepthNormalOnlyPass |") else line)
                    for camera, line in before]
        check(sum(a != b for a, b in zip(before, expected)) == 2 and expected == after,
              "Expected only the two world depth-normal stencil channels to change")
    if trial == "aoblur":
        world = [line for camera, line in before if camera == "NOVR Main Camera"]
        for prefix in ("Blit SSAO", "DepthNormalOnlyPass |", "AO finalTexture _ScreenSpaceOcclusionTexture",
                       "AO AOTexture _SSAO_OcclusionTexture0", "AO blurTexture _SSAO_OcclusionTexture1"):
            check(sum(line.startswith(prefix) for line in world) == 2, f"Missing stereo {prefix}")
        expected = [(camera, line.replace(" R8G8B8A8_UNorm ", " R8_UNorm ")
                     if camera == "NOVR Main Camera" and line.startswith(("AO AOTexture ", "AO blurTexture "))
                     else line) for camera, line in before]
        check(sum(a != b for a, b in zip(before, expected)) == 4 and expected == after,
              "Expected only the two intermediate AO textures per eye to switch to R8")
    if trial == "reconstruct":
        check(sum(line == "Blit SSAO" for _, line in before) == 2, "Missing AO")
        check(sum(line.startswith("DepthNormalOnlyPass |") for _, line in before) == 2 and
              sum(line.startswith("Draw Depth Only |") for _, line in after) == 2,
              "Missing normal source change")
        check([r for r in before if not r[1].startswith("DepthNormalOnlyPass |")] ==
              [r for r in after if not r[1].startswith("Draw Depth Only |")], "Unexpected pass change")
    if trial == "ambient":
        def world_passes(rows):
            return [line.split(" |")[0] for camera, line in rows if camera == "NOVR Main Camera"]
        a, b = world_passes(before), world_passes(after)
        check(a.count("DepthNormalOnlyPass") == a.count("Blit SSAO") == b.count("Copy Depth") == 2,
              "Missing expected ambient passes")
        check([p for p in a if p not in ("DepthNormalOnlyPass", "Blit SSAO")] ==
              [p for p in b if p != "Copy Depth"], "Unexpected ambient graph change")
        check([r for r in before if r[0] != "NOVR Main Camera"] ==
              [r for r in after if r[0] != "NOVR Main Camera"], "Cockpit graph changed")
        for mode, replacement in (("normals", "DepthNormalOnlyPass"), ("depth", "Draw Depth Only")):
            observed = world_passes(graph(root, mode))
            expected = [replacement if p == "DepthNormalOnlyPass" else p for p in a if p != "Blit SSAO"]
            check(observed == expected, f"Unexpected {mode} graph change")
    if trial == "occluders" and "coverage=True" in (root / "occluders.txt").read_text():
        indices = [i for i, (_, line) in enumerate(after) if line.startswith("NOVR Cockpit Coverage")]
        check(len(indices) == 2, "Expected a coverage pass per eye")
        for index in indices:
            camera, line = after[index]
            check(camera == "NOVR Main Camera" and after[index-1][1].startswith("Draw Depth Only")
                  and after[index+1][1].startswith("DrawObjectsPass") and " | depth=" in line
                  and line.split(" | depth=")[1] == after[index+1][1].split(" | depth=")[1],
                  "Coverage must precede world shading and share its depth attachment")
        check([row for i, row in enumerate(after) if i not in indices] == before, "Unexpected camera graph change")
    elif trial in ("terrainpack", "terraindepth", "solartiles", "scenerytiles", "terraincache", "terrainfar", "terrainfilter", "terrainorder", "treeorder", "occluders", "nearshadow", "hudcull", "allocation", "tiles", "cloudscale", "cloudsteps", "cloudspacing", "cloudstride"):
        check(before == after, "Unexpected graph change during draw trial")
    if trial in ("color", "stack"):
        def copy(entry):
            return entry[1].startswith("Downsample Color | color=_CameraOpaqueTexture")
        check(sum(map(copy, before)) == 4 and sum(map(copy, after)) == 2, "Expected four copies reduced to two")
        if trial == "color":
            check([e for e in before if e[0] != "NOVR Main Camera" or not copy(e)] == after,
              "Unexpected render graph change")
        check(all(c == "cockpitRenderer" for c, line in after if copy((c, line))), "Missing cockpit copy")
    if trial in ("decal", "stack"):
        for rows, count in ((before, 2), (after, 0)):
            check(sum(line.startswith("Draw DBuffer") for _, line in rows) == count, "Unexpected decal count")
    if trial in ("post", "stack"):
        for rows, count in ((before, 2), (after, 0)):
            check(sum(line.startswith("Camera postProcessingRenderer ") for _, line in rows) == count,
                  "Unexpected post camera count")
            order = ("NOVR Clipped HUD", "Blit Bloom Mipmaps", "Blit Post Processing", "NOVR HUD", "FinalBlitPass")
            observed = [prefix for _, line in rows for prefix in order if line.startswith(prefix)]
            check(observed == list(order) * 2, f"Changed stereo HUD or post order: {observed}")
    for label in ("NOVR Clipped HUD", "NOVR HUD", "FinalBlitPass"):
        check(sum(line.startswith(label) for _, line in after) == 2, f"Expected two {label} passes")
    weak_controls = []
    failures = []
    for eye in (0, 1):
        a, b = image(root, "reference", eye), image(root, "reference2", eye)
        check(a.shape == b.shape, "Reference dimensions changed")
        baseline = int(np.abs(a-b).max())
        print(f"Eye {eye} {a.shape[1]}x{a.shape[0]} reference maximum difference {baseline}/255")
        if trial == "cockpitalpha":
            solid = None
            for stage in ("opaque", "transparent"):
                alpha = np.fromfile(root / f"{stage}-eye{eye}.f16", dtype="<f2").reshape(a.shape[:2])
                check(np.isfinite(alpha).all(), "Invalid alpha")
                mask = alpha == 1
                check(mask.any() and not mask.all(), "Empty or saturated coverage")
                if solid is not None:
                    print(f"  Fully opaque pixels changed by transparent draws: {np.count_nonzero(mask != solid)}")
                solid = mask
                print(f"  {stage}: zero {(alpha == 0).mean():.3%}, one {(alpha == 1).mean():.3%}, "
                      f"other {((alpha != 0) & (alpha != 1)).mean():.3%}")
        if trial == "occluders":
            log = (root / "occluders.txt").read_text()
            error = float(re.search(r"maxViewOrProjectionDifference=([^ ]+)", log)[1])
            check(error < 1e-4, f"World and cockpit matrices diverged by {error}")
            exposed, masked = image(root, "exposed", eye), image(root, "masked", eye)
            affected = np.abs(exposed - masked).max(axis=2) > 32
            area = float(affected.mean())
            print(f"  Exposed-world control changed {area:.2%} of the eye by >32/255")
            if area <= .01:
                weak_controls.append(eye)
            # The exposed-world diagnostic still goes through canopy refraction,
            # bloom and tone mapping. Treat this as a footprint estimate only.
            coverage = root / f"opaque-eye{eye}.f16"
            if coverage.exists():
                alpha = np.fromfile(coverage, dtype="<f2").reshape(a.shape[:2])
                solid = alpha == 1
                check(solid.any() and not solid.all(), "Invalid opaque control")
                near = alpha > 0
                for axis in (0, 1):
                    margin = near.copy()
                    for shift in range(1, 5):
                        lo, hi = [slice(None)] * 2, [slice(None)] * 2
                        lo[axis], hi[axis] = slice(None, -shift), slice(shift, None)
                        margin[tuple(lo)] |= near[tuple(hi)]
                        margin[tuple(hi)] |= near[tuple(lo)]
                    near = margin
                print(f"  Fully opaque {solid.mean():.3%}, affected within solid "
                      f"{(affected & solid).mean():.3%} of eye, outside 4px margin "
                      f"{np.count_nonzero(affected & ~near)} pixels")
                del exposed, masked
        if trial == "allocation":
            control = image(root, "painted", eye)
            changed = int((np.abs(a - control).max(axis=2) > 32).sum())
            print(f"  Cloud control changed {changed} pixels by >32/255")
            check(changed > a.shape[0] * a.shape[1] * .01, "Cloud clear control ineffective")
        modes = ["skip", "skip2"]
        if direct:
            modes += ["direct", "direct2"]
        if trial in ("scenerytiles","solartiles"):
            control = image(root, "hidden", eye)
            outside = np.maximum(np.minimum(a,b)-control,control-np.maximum(a,b))
            changed = (outside.max(axis=2)>5).sum()
            print(f"  scenery omission control pixels >5/255: {changed}")
            check(changed > 100, "No visible scenery in comparison")
        if trial == "ambient":
            modes += ["normals", "normals2", "depth", "depth2", "reference3"]
        if trial == "allocation":
            modes += ["placebo", "margin", "margin2", "placebo2"]
        for mode in modes:
            c = image(root, mode, eye)
            check(c.shape == a.shape, "Trial dimensions changed")
            delta = np.maximum(np.minimum(a, b)-c, c-np.maximum(a, b))
            outside = int((delta.max(axis=2) > 5).sum())
            print(f"  {mode} pixels outside reference range by >5/255: {outside}")
            if outside:
                failures.append(f"{mode} eye {eye}")
                if review:
                    review_pixels(delta.max(axis=2), mode)
    timings = (root / f"{trial}-costs.txt").read_text().splitlines()
    for mode in (("reference", "skip", "direct") if direct else ("reference", "skip")):
        rows = [row for row in timings if row.startswith(mode)]
        check(len(rows) == 3, "Incomplete timing series")
        gpu = [float(re.search(r"GPU ([0-9.]+)ms", row)[1]) for row in rows]
        print(f"{mode} average of three GPU means {mean(gpu):.3f} ms")
    pixel_result(failures, review)
    check(not weak_controls, f"Cockpit occlusion control ineffective in eyes {weak_controls}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("results", type=Path)
    parser.add_argument("--review", action="store_true",
                        help="Locate image differences for visual inspection, keeping structural checks strict")
    args = parser.parse_args()
    verify(args.results, args.review)
