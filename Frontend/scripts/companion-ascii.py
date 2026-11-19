"""Convert the companion artwork into pixel-art animation frames.

Reads public/companion/<pose>-128.webp (input only, never written) and writes
src/components/ui/companion-frames.ts. Run from Frontend/ after the artwork
changes:  python scripts/companion-ascii.py   (needs: pip install pillow)

Each pose keeps its original colours: the art is reduced to a small palette,
and every frame is text with one palette key per pixel (a space is empty),
the same colour-key idea as the vendored ascii-magic kit.

The art is one still per pose, so the motion is derived from it: the parts
are found by colour (orange claws, dark eyes on the face, the green screen
light, the completed sparkles) and moved per frame, a few small props are
drawn in (a message packet, sleep z's), and the whole body bobs.
"""
import colorsys
import json
from collections import Counter
from pathlib import Path
from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
POSES = ['generating', 'request-sent', 'request-received', 'away', 'completed', 'offline']
KEYS = '0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ'  # the ascii-magic kit's colour keys
COLORS = 32  # enough that small accents like the green screen light survive
# Pixels per side. Companion draws the smallest set at least as sharp as its slot on screen,
# so it only ever scales down; 128 is the artwork's own resolution.
SIZES = [32, 64, 128]
FRAMES = 8
# Whole-pixel hop per frame, in pixels of the 32 set (4 source pixels), so motion steps instead of gliding.
BOB = [0, 0, 1, 1, 0, 0, 1, 1]

Point = tuple[int, int]


# ── finding the parts ─────────────────────────────────────────────────

def components(points: set[Point], min_size: int = 4) -> list[set[Point]]:
    """4-connected groups of points, largest first."""
    seen: set[Point] = set()
    groups = []
    for start in points:
        if start in seen:
            continue
        seen.add(start)
        stack, group = [start], set()
        while stack:
            x, y = stack.pop()
            group.add((x, y))
            for n in ((x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1)):
                if n in points and n not in seen:
                    seen.add(n)
                    stack.append(n)
        if len(group) >= min_size:
            groups.append(group)
    return sorted(groups, key=len, reverse=True)


class Parts:
    def __init__(self, im: Image.Image):
        px = im.load()
        self.orange, self.green, self.face, self.dark, self.light = set(), set(), set(), set(), set()
        for y in range(im.height):
            for x in range(im.width):
                r, g, b, a = px[x, y]
                if a < 128:
                    continue
                h, s, v = colorsys.rgb_to_hsv(r / 255, g / 255, b / 255)
                if 0.03 < h < 0.1 and s > 0.45 and v > 0.7:
                    self.orange.add((x, y))
                if g > r + 40 and g > 150:
                    self.green.add((x, y))
                if r > 225 and g > 205 and b > 160:
                    self.face.add((x, y))
                if v < 0.2:
                    self.dark.add((x, y))
                if r > 200 and g > 200 and b > 150:
                    self.light.add((x, y))
        fx = [x for x, _ in self.face]
        fy = [y for _, y in self.face]
        box = (min(fx), min(fy), max(fx), max(fy))
        inside = {p for p in self.dark if box[0] <= p[0] <= box[2] and box[1] <= p[1] <= box[3]}
        # Eyes: the two biggest dark blobs on the face (mouth marks are smaller).
        self.eyes = [e for e in components(inside) if len(e) < 100][:2]
        self.claws = components(self.orange)
        self.face_colour = Counter(px[p] for p in self.face).most_common(1)[0][0]
        self.dark_colour = Counter(px[p] for p in self.dark).most_common(1)[0][0]
        self.green_colour = Counter(px[p] for p in self.green).most_common(1)[0][0] if self.green else None

    def claw_at(self, x: int, y: int) -> set[Point]:
        """The claw whose box holds (x, y) in source pixels."""
        for claw in self.claws:
            xs = [p[0] for p in claw]
            ys = [p[1] for p in claw]
            if min(xs) <= x <= max(xs) and min(ys) <= y <= max(ys):
                return claw
        raise AssertionError(f'no claw at {x},{y}')


# ── moving them ───────────────────────────────────────────────────────

def shift(im: Image.Image, part: set[Point], dx: int, dy: int) -> None:
    """Move a part; the gap it leaves is filled from what lay beyond it, away from the motion."""
    if not dx and not dy:
        return
    px = im.load()
    colours = {p: px[p] for p in part}
    sx = -1 if dx > 0 else 1 if dx < 0 else 0
    sy = -1 if dy > 0 else 1 if dy < 0 else 0
    for x, y in part:
        k, fill = 1, (0, 0, 0, 0)
        while (x + sx * k, y + sy * k) in part:
            k += 1
        q = (x + sx * k, y + sy * k)
        if 0 <= q[0] < im.width and 0 <= q[1] < im.height:
            fill = px[q]
        px[x, y] = fill
    for (x, y), c in colours.items():
        if 0 <= x + dx < im.width and 0 <= y + dy < im.height:
            px[x + dx, y + dy] = c


def box(part: set[Point], grow: int = 0) -> tuple[int, int, int, int]:
    xs = [x for x, _ in part]
    ys = [y for _, y in part]
    return min(xs) - grow, min(ys) - grow, max(xs) + grow, max(ys) + grow


def fill(im: Image.Image, area: tuple[int, int, int, int], colour) -> None:
    px = im.load()
    for y in range(max(0, area[1]), min(im.height, area[3] + 1)):
        for x in range(max(0, area[0]), min(im.width, area[2] + 1)):
            px[x, y] = colour


def blink(im: Image.Image, parts: Parts) -> None:
    """Close the eyes: cover each with face colour (edges included), then draw a slit three pixels tall."""
    for eye in parts.eyes:
        x0, y0, x1, y1 = box(eye, 1)
        fill(im, (x0, y0, x1, y1), parts.face_colour)
        mid = (y0 + y1) // 2
        fill(im, (x0 + 1, mid - 1, x1 - 1, mid + 1), parts.dark_colour)


def light_off(im: Image.Image, parts: Parts) -> None:
    """Switch the screen light off, its soft edge too, by painting it the screen's own colour."""
    if parts.green:
        area = box(parts.green, 1)
        fill(im, area, im.getpixel((area[0] - 2, (area[1] + area[3]) // 2)))


B = 4  # one prop pixel = 4 source pixels = one pixel of the 32 set, so props stay chunky at every size


def stamp(im: Image.Image, rows: list[str], bx: int, by: int, colours: dict[str, tuple]) -> None:
    """Draw a sprite on the prop grid at block (bx, by); each character is one B x B block."""
    for r, row in enumerate(rows):
        for c, ch in enumerate(row):
            if ch != ' ':
                x, y = (bx + c) * B, (by + r) * B
                fill(im, (x, y, x + B - 1, y + B - 1), colours[ch])


ZED = ['zzz', '  z', ' z ', 'z  ', 'zzz']
# Steam puffs, growing then breaking up.
PUFF = [[' ss ', 'swws', ' ss '], [' sss ', 'swwws', 'swwws', ' sss '], ['ss  s', 'swws ', ' s ss'], ['s   s', '  s  ']]
# Pipe metal and steam; 'd' (outline) is filled in from the pose's own dark colour.
METAL = {'m': (125, 132, 141, 255), 'l': (184, 190, 198, 255), 'j': (92, 98, 106, 255),
         's': (201, 207, 212, 255), 'w': (242, 244, 245, 255)}


def pipe(im: Image.Image, ink: dict, bx: int, top: int, bottom: int, cols: str) -> None:
    """A vertical steam pipe on the prop grid, rows top..bottom, with a flange at each end and a joint between."""
    for by in range(top, bottom + 1):
        stamp(im, [cols], bx, by, ink)
    for by in (top, (top + bottom) // 2, bottom):
        stamp(im, ['d' + 'j' * len(cols) + 'd'], bx - 1, by, ink)


def animate(pose: str, art: Image.Image) -> list[Image.Image]:
    """Eight frames for a pose, each a copy of the still with its parts moved."""
    parts = Parts(art)
    ink = {**METAL, 'd': parts.dark_colour, 'z': parts.face_colour}
    out = []
    for f in range(FRAMES):
        im = art.copy()
        if pose == 'generating':
            # Typing: the claws take turns on the keys, the screen light flickers with the output.
            left, right = parts.claw_at(60, 100), parts.claw_at(105, 95)
            shift(im, left if f % 2 == 0 else right, 0, -4)
            if f in (2, 3, 6):
                light_off(im, parts)
            if f == 5:
                blink(im, parts)
        elif pose == 'away':
            # Idle at the keyboard: a slow peck now and then, a long blink.
            left, right = parts.claw_at(60, 95), parts.claw_at(100, 90)
            if f in (1, 2):
                shift(im, left, 0, -B)
            if f in (5,):
                shift(im, right, 0, -B)
            if f in (6, 7):
                blink(im, parts)
        elif pose == 'request-sent':
            # The claw pumps; steam climbs a chimney out of the back of the shell and puffs off the top.
            claw = parts.claw_at(120, 95)
            if f in (0, 1):
                shift(im, claw, 0, -B)
            pipe(im, ink, 1, 4, 12, 'dmld')
            if f <= 3:
                stamp(im, ['ww', 'ww'], 2, [10, 8, 6, 4][f], ink)
            # Puff out the top, drifting off; frames 0-2 keep the last wisp so the steam never stops.
            puff = f - 3 if f >= 3 else 3
            stamp(im, PUFF[min(puff, 3)], [1, 1, 2, 3, 4][min(puff, 4)], 0, ink)
            if f == 6:
                blink(im, parts)
        elif pose == 'request-received':
            # Steam comes down a pipe from above, puffs out over the held claw, which dips with the catch.
            claw = parts.claw_at(10, 82)
            if f in (4, 5):
                shift(im, claw, 0, B)
            pipe(im, ink, 0, 0, 13, 'dmld')
            if f <= 3:
                stamp(im, ['ww', 'ww'], 1, [1, 4, 7, 10][f], ink)
            if 4 <= f <= 7:
                stamp(im, PUFF[f - 4], 0, 14, ink)
            if f == 7:
                blink(im, parts)
        elif pose == 'completed':
            # Celebrate: claws up together, the sparkles flash.
            sparkles = {p for p in parts.light if p[0] >= 108 and p[1] <= 45}
            if f % 2:
                for p in sparkles:
                    im.putpixel(p, (0, 0, 0, 0))
            if f in (1, 2, 5, 6):
                for claw in parts.claws[:2]:
                    shift(im, claw, 0, -4)
            if f == 3:
                blink(im, parts)
        elif pose == 'offline':
            # Asleep: z's drift up from the head and fade, the screen light is off half the time.
            for start in (0, 4):
                step = (f - start) % FRAMES
                if step < 4:
                    stamp(im, ZED, 23 + step, 9 - step * 2, ink)
            if f >= 4:
                light_off(im, parts)
        out.append(im)
    return out


# ── pixelating ────────────────────────────────────────────────────────

def square(art: Image.Image) -> Image.Image:
    # Centre on a square canvas (as object-contain did) so every pose shares one grid.
    side = max(art.size)
    im = Image.new('RGBA', (side, side))
    im.paste(art, ((side - art.width) // 2, (side - art.height) // 2))
    return im


def palette(images: list[Image.Image]) -> tuple[list[str], list[list[int | None]]]:
    """The pose's main colours across all frames, and each frame's per-pixel palette index (None = transparent)."""
    frames = [list(im.getdata()) for im in images]
    solid = [p[:3] for pixels in frames for p in pixels if p[3] > 128]
    strip = Image.new('RGB', (len(solid), 1))
    strip.putdata(solid)
    reduced = strip.quantize(COLORS, dither=Image.Dither.NONE)
    rgb = reduced.getpalette()[: COLORS * 3]
    indexes = iter(reduced.getdata())
    owners = [[next(indexes) if p[3] > 128 else None for p in pixels] for pixels in frames]
    return [f'#{rgb[i]:02x}{rgb[i + 1]:02x}{rgb[i + 2]:02x}' for i in range(0, len(rgb), 3)], owners


def frame(size: int, owner: list[int | None], pixels: int, dy: float) -> str:
    cell = size / pixels
    lines = []
    for r in range(pixels):
        line = ''
        for c in range(pixels):
            samples = [
                owner[y * size + x]
                for y in range(int((r + dy) * cell), int((r + 1 + dy) * cell))
                for x in range(int(c * cell), int((c + 1) * cell))
                if 0 <= y < size
            ]
            solid = [s for s in samples if s is not None]
            # The cell's most common colour keeps edges crisp instead of blending them.
            line += KEYS[Counter(solid).most_common(1)[0][0]] if len(solid) >= 0.35 * max(1, len(samples)) and solid else ' '
        lines.append(line)
    return '\n'.join(lines)


def main() -> None:
    out = ['// Generated by scripts/companion-ascii.py from public/companion. Do not edit by hand.',
           "import type { CompanionPose } from '../../data/fixtures'", '',
           '/** Per pose: its palette, and frames with one palette key per pixel (space = empty). */',
           'export const COMPANION_ART: Record<',
           '  ' + ' | '.join(map(str, SIZES)) + ',',
           '  Record<CompanionPose, { palette: string[]; frames: string[] }>',
           '> = {']
    colors = {}
    for pose in POSES:
        still = Image.open(ROOT / 'public' / 'companion' / f'{pose}-128.webp').convert('RGBA')
        colors[pose] = palette([square(im) for im in animate(pose, still)])
    side = {pose: max(Image.open(ROOT / 'public' / 'companion' / f'{pose}-128.webp').size) for pose in POSES}
    for pixels in SIZES:
        out.append(f'  {pixels}: {{')
        for pose in POSES:
            hexes, owners = colors[pose]
            frames = [frame(side[pose], owner, pixels, BOB[i] * pixels / 32) for i, owner in enumerate(owners)]
            assert all(len(line) == pixels for f in frames for line in f.split('\n')), pose
            out.append(f"    '{pose}': {{")
            out.append(f'      palette: {json.dumps(hexes)},')
            out.append('      frames: [')
            out += [f'        {json.dumps(f)},' for f in frames]
            out.append('      ],')
            out.append('    },')
        out.append('  },')
    out.append('}')
    (ROOT / 'src' / 'components' / 'ui' / 'companion-frames.ts').write_text('\n'.join(out) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
