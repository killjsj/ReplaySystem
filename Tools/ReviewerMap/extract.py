"""Import the installed SCP:SL 15 client's map definitions into the local reviewer cache."""
import argparse
import io
import json
import os
import struct
from pathlib import Path

import UnityPy


class Fields(io.BytesIO):
    def value(self, fmt):
        return struct.unpack("<" + fmt, self.read(struct.calcsize("<" + fmt)))

    def integer(self):
        return self.value("i")[0]

    def array(self, read):
        n = self.integer()
        if not 0 <= n <= 4096:
            raise ValueError("Unrecognized SCPSL map serialization")
        return [read() for _ in range(n)]


def extract(game, output):
    files = ["level2", "sharedassets2.assets", "resources.assets", "globalgamemanagers.assets"]
    env = UnityPy.load(*(str(game / f) for f in files))
    assets = {a.name: a for a in env.assets}
    level = assets["level2"]
    scripts = {o.path_id: o.read().m_ClassName for o in assets["globalgamemanagers.assets"].objects.values()
               if o.type.name == "MonoScript"}

    def script(o):
        if o.type.name == "MonoBehaviour":
            return scripts.get(struct.unpack_from("<q", o.get_raw_data(), 20)[0])

    def pointer(f, data):
        external, key = data.value("iq")
        if external:
            f = assets[Path(f.externals[external - 1].path).name]
        return f.objects[key]

    def fields(obj):
        # GameObject, enabled, script and empty name precede the serialized fields.
        data = Fields(obj.get_raw_data())
        data.seek(32)
        return data

    output.mkdir(exist_ok=True, parents=True)
    images = set()

    def room(prefab):
        data = fields(prefab)
        low, high, weight, adjacent, _, special = data.value("iifffi")
        f = prefab.assets_file
        obj = pointer(f, Fields(prefab.get_raw_data())).read()
        components = (f.objects[c.component.m_PathID] for c in obj.m_Component)
        room_id = next(c for c in components if script(c) in ("RoomIdentifier", "MultiLevelRoomIdentifier"))
        meta = fields(room_id)
        shape, name, zone = meta.value("iii")
        sprite = pointer(f, meta)
        icon = f"{sprite.assets_file.name}-{sprite.path_id}.png"
        if icon not in images:
            # Keep the entire source rectangle: Unity's tight sprite trims the
            # transparent margins needed to line up the hallways on a 15 m grid.
            source = sprite.read()
            image = source.m_RD.texture.read().image
            rect = source.m_Rect
            x, y = round(rect.x), image.height - round(rect.y + rect.height)
            image.crop((x, y, x + round(rect.width), y + round(rect.height))).save(output / icon)
            images.add(icon)
        return dict(Label=obj.m_Name, Shape=shape, Name=name, Zone=zone, Icon=icon, Min=low,
                    Max=high, Weight=weight, Adjacent=adjacent, Special=bool(special))

    components = {script(o): o for o in level.objects.values() if o.type.name == "MonoBehaviour"}
    data = fields(components["MapAtlasInterpreter"])

    def glyph():
        rgb = data.value("4B")[:3]
        dx, dy, shape = data.value("iii")
        specific = data.array(data.integer)
        angles = data.array(lambda: data.value("f")[0])
        return rgb, dx, dy, shape, specific, angles

    glyphs = data.array(glyph)

    def atlas(texture):
        image = texture.read().image.convert("RGB")
        step, start, y = 1, 0, 0
        cells = []
        while y < image.height:
            x = start
            while x < image.width:
                pixel = image.getpixel((x, image.height - 1 - y))
                for rgb, dx, dy, shape, specific, angles in glyphs:
                    if all(abs(a - b) <= 5 for a, b in zip(rgb, pixel)):
                        if step == 1:
                            x += dx
                            y += dy
                            step, start = 3, x % 3
                        cells.append(dict(X=x // 3, Z=y // 3, Shape=shape, Specific=specific, Angles=angles))
                        break
                x += step
            y += step
        if not cells:
            raise ValueError("Empty map atlas")
        return cells

    order = fields(components["SeedSynchronizer"])
    zones = []
    for gen in order.array(lambda: pointer(level, order)):
        data = fields(gen)
        zone = data.integer()
        if zone == 5:  # Pocket dimension has no 079 facility diagram
            continue
        if script(gen) == "SingleRoomZoneGenerator":
            x, height, z = data.value("fff")
            data.read(28)
            candidates = [room(pointer(level, data))]
            atlases, turn = [], 0
        else:
            height = data.value("f")[0]
            candidates = data.array(lambda: room(pointer(level, data)))
            atlases = data.array(lambda: atlas(pointer(level, data)))
            x = z = turn = 0
            if script(gen) == "EntranceZoneGenerator":
                data.read(24)
                x, _, z, turn = data.value("ffff")
        zones.append(dict(Id=zone, Height=height, X=x, Z=z, Turn=turn, Rooms=candidates, Atlases=atlases))
        print(f"Zone {zone}: {len(candidates)} prefabs, {len(atlases)} atlases")
    if sorted(zone["Id"] for zone in zones) != [1, 2, 3, 4]:
        raise ValueError("Unexpected facility zones")
    manifest = output / "facility.json"
    temp = manifest.with_suffix(".tmp")
    temp.write_text(json.dumps(zones, separators=(",", ":")), encoding="utf-8")
    temp.replace(manifest)
    print(f"{len(images)} icons imported into {output}")


if __name__ == "__main__":
    args = argparse.ArgumentParser()
    args.add_argument("game", type=Path, help="Client SCPSL_Data folder")
    args.add_argument("--output", type=Path, default=Path(os.getenv("APPDATA", ".")) /
                      "Godot/app_userdata/ReplayReviewer/Map15")
    opts = args.parse_args()
    extract(opts.game, opts.output)
