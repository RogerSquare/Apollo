#!/usr/bin/env python3
"""Draws Pythia Host's icons: the program's, the web console's and the built-in tray's.

The mark is the one on Pythia's Vision Pro icon, from the same numbers (that repository's
tools/make-icon.py): three wisps of vapour rising to a single point, gold on black, inside a
thin gold ring. Small sizes drop the ring and thicken the wisps so that they still read.

    python scripts/fork/make-icons.py            # writes every file listed in FILES below

The three state icons of the built-in tray carry a small badge: green while a device is
streaming, grey while a session is paused, red while the PC is locked.

Needs Pillow. Re-run after changing the drawing; the results are committed.
"""
import os

from PIL import Image, ImageDraw

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')
WEB = os.path.join(ROOT, 'src_assets', 'common', 'assets', 'web', 'public', 'images')

GOLD = (229, 166, 74)
BLACK = (14, 13, 12)
BADGES = {'playing': (70, 190, 120), 'pausing': (150, 146, 136), 'locked': (224, 72, 72)}

# The drawing, in a 1024 box. Each wisp is one cubic curve: start, two control points, end.
STROKE = 58
SCALE = 1.12
ORIGIN = (512, 532)
LEFT = ((392, 770), (312, 660), (472, 580), (392, 470))
CENTRE = ((512, 800), (422, 660), (602, 540), (512, 400))
RIGHT = ((632, 770), (552, 660), (712, 580), (632, 470))
DOT = ((512, 282), 46)
RING_RADIUS = 432
RING_WIDTH = 16

ICO_SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)


def look(size):
    """How the mark is drawn at a size: how much larger, how much thicker, and whether ringed."""
    if size <= 24:
        return {'scale': 1.36, 'stroke': 1.22, 'ring': False}
    if size <= 48:
        return {'scale': 1.26, 'stroke': 1.25, 'ring': False}
    if size <= 64:
        return {'scale': 1.08, 'stroke': 1.2, 'ring': True, 'ring_width': 2.2}
    return {'scale': 1.0, 'stroke': 1.0, 'ring': True, 'ring_width': 1.0}


def place(point, grow):
    scale = SCALE * grow
    return (point[0] - ORIGIN[0]) * scale + 512, (point[1] - ORIGIN[1]) * scale + 512


def draw(size, badge=None, disc=True):
    """The icon at one size. Drawn large and shrunk, for smooth edges."""
    over = 8 if size <= 64 else 4 if size <= 256 else 2
    work = size * over
    unit = work / 1024.0
    how = look(size)
    img = Image.new('RGBA', (work, work), (0, 0, 0, 0))
    pen = ImageDraw.Draw(img)
    if disc:
        pen.ellipse((0, 0, work - 1, work - 1), fill=BLACK + (255,))
        if how['ring']:
            width = RING_WIDTH * how['ring_width']
            for radius, colour in ((RING_RADIUS + width / 2, GOLD), (RING_RADIUS - width / 2, BLACK)):
                r = radius * unit
                pen.ellipse((work / 2 - r, work / 2 - r, work / 2 + r, work / 2 + r), fill=colour + (255,))
    grow = how['scale']
    r = STROKE / 2 * SCALE * grow * how['stroke'] * unit
    for curve in (LEFT, CENTRE, RIGHT):
        (x0, y0), (x1, y1), (x2, y2), (x3, y3) = [place(p, grow) for p in curve]
        steps = 600
        for i in range(steps + 1):
            t = i / steps
            a, b, c, d = (1 - t) ** 3, 3 * (1 - t) ** 2 * t, 3 * (1 - t) * t ** 2, t ** 3
            x = (a * x0 + b * x1 + c * x2 + d * x3) * unit
            y = (a * y0 + b * y1 + c * y2 + d * y3) * unit
            pen.ellipse((x - r, y - r, x + r, y + r), fill=GOLD + (255,))
    (cx, cy), dot = place(DOT[0], grow), DOT[1] * SCALE * grow * min(how['stroke'], 1.5) * unit
    pen.ellipse((cx * unit - dot, cy * unit - dot, cx * unit + dot, cy * unit + dot), fill=GOLD + (255,))
    if badge:
        # Bottom right, with a black edge so it stands clear of the mark.
        radius = work * (0.21 if size <= 32 else 0.17)
        centre = work - radius - work * 0.02
        edge = radius * 1.28
        pen.ellipse((centre - edge, centre - edge, centre + edge, centre + edge), fill=BLACK + (255,))
        pen.ellipse((centre - radius, centre - radius, centre + radius, centre + radius), fill=BADGES[badge] + (255,))
    return img.resize((size, size), Image.LANCZOS)


def ico(path, badge=None):
    images = [draw(size, badge) for size in ICO_SIZES]
    largest = images[-1]
    largest.save(path, format='ICO', sizes=[(s, s) for s in ICO_SIZES], append_images=images[:-1])


def svg(path, badge=None, disc=True):
    """The same drawing as a vector file, at the full-size look."""
    def d(curve):
        (x0, y0), (x1, y1), (x2, y2), (x3, y3) = [place(p, 1.0) for p in curve]
        return f'M{x0:.1f} {y0:.1f}C{x1:.1f} {y1:.1f} {x2:.1f} {y2:.1f} {x3:.1f} {y3:.1f}'

    gold = '#%02x%02x%02x' % GOLD
    black = '#%02x%02x%02x' % BLACK
    (cx, cy), r = place(DOT[0], 1.0), DOT[1] * SCALE
    parts = ['<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1024 1024">']
    if disc:
        parts.append(f'<circle cx="512" cy="512" r="512" fill="{black}"/>')
        parts.append(f'<circle cx="512" cy="512" r="{RING_RADIUS}" fill="none" stroke="{gold}" stroke-width="{RING_WIDTH}"/>')
    parts.append(f'<g fill="none" stroke="{gold}" stroke-width="{STROKE * SCALE:.1f}" stroke-linecap="round">')
    parts.extend(f'<path d="{d(curve)}"/>' for curve in (LEFT, CENTRE, RIGHT))
    parts.append('</g>')
    parts.append(f'<circle cx="{cx:.1f}" cy="{cy:.1f}" r="{r:.1f}" fill="{gold}"/>')
    if badge:
        colour = '#%02x%02x%02x' % BADGES[badge]
        parts.append(f'<circle cx="830" cy="830" r="222" fill="{black}"/><circle cx="830" cy="830" r="174" fill="{colour}"/>')
    parts.append('</svg>')
    with open(path, 'w', encoding='utf-8', newline='\n') as out:
        out.write('\n'.join(parts) + '\n')


def main():
    os.makedirs(WEB, exist_ok=True)
    # The program and the installer.
    ico(os.path.join(ROOT, 'pythia-host.ico'))
    draw(1024).save(os.path.join(ROOT, 'pythia-host.png'))
    svg(os.path.join(ROOT, 'pythia-host.svg'))
    # The web console: its tab icon and the mark beside its name.
    ico(os.path.join(WEB, 'pythia-host.ico'))
    draw(16).save(os.path.join(WEB, 'logo-pythia-host-16.png'))
    draw(90).save(os.path.join(WEB, 'logo-pythia-host-45.png'))     # shown 45 high, drawn at twice that
    svg(os.path.join(WEB, 'logo-pythia-host.svg'))
    # The built-in tray's three states.
    for state in BADGES:
        ico(os.path.join(WEB, f'pythia-host-{state}.ico'), state)
        draw(16, state).save(os.path.join(WEB, f'pythia-host-{state}-16.png'))
        draw(90, state).save(os.path.join(WEB, f'pythia-host-{state}-45.png'))
        draw(1024, state).save(os.path.join(WEB, f'pythia-host-{state}.png'))
        svg(os.path.join(WEB, f'pythia-host-{state}.svg'), state)
    print('icons written')


if __name__ == '__main__':
    main()
