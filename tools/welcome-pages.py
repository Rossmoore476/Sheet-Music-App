"""
Makes the page images for Home's welcome picture (src/Assets/Welcome, drawn by src/ScoreDeskArt.cs).

They're pages of Holst's The Planets (Boosey & Hawkes, plate 15970), from IMSLP's scan of the full score, #05396:
public domain. Each image is just its page's ink, already turned to the angle the page lies at in the picture's fan, so
the app draws it upright (only the image decoder resamples it, which keeps the small print sharper than turning it at
run time would).

    python tools/welcome-pages.py <the score's PDF> [pdftoppm]

Needs Pillow and numpy, and pdftoppm (Poppler's; MiKTeX and Git for Windows have one). Keep PAGE and PAGES in step with
ScoreDeskArt's PageWidth, PageHeight and the angles it gives each page.
"""
import math
import os
import subprocess
import sys
import tempfile

import numpy as np
from PIL import Image

PAGE = (230, 304)   # a page's size, in DIPs
PAGES = [(75, -20), (77, -40), (78, 2)]   # the PDF's page number, and its angle (degrees clockwise)
SCALE = 2           # pixels per DIP in the images: they're decoded down to the display's scale
SUPERSAMPLE = 4     # turned at this many times that, then scaled down
INK_GAIN = 1.6      # darkens faint ink (thin staves and stems come out pale this small) more than strong


def box(angle):
    """The image's size, in DIPs: the turned page's bounding box with a margin, a multiple of 4 (so it's a whole number
    of pixels at 125%, 150% and 175% too). ScoreDeskArt works it out the same way."""
    a = math.radians(angle)
    w, h = PAGE
    bw = w * abs(math.cos(a)) + h * abs(math.sin(a))
    bh = w * abs(math.sin(a)) + h * abs(math.cos(a))
    return math.ceil((bw + 2) / 4) * 4, math.ceil((bh + 2) / 4) * 4


def main():
    pdf = sys.argv[1]
    pdftoppm = sys.argv[2] if len(sys.argv) > 2 else 'pdftoppm'
    out = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'src', 'Assets', 'Welcome')
    with tempfile.TemporaryDirectory() as scans:
        for number, angle in PAGES:
            stem = os.path.join(scans, f'p{number}')
            subprocess.run([pdftoppm, '-f', str(number), '-l', str(number), '-r', '300', '-gray', '-png', '-singlefile', pdf, stem], check=True)
            scan = Image.open(stem + '.png').convert('L')

            w, h = PAGE
            ss = SCALE * SUPERSAMPLE
            ink = Image.fromarray(255 - np.asarray(scan)).resize((w * ss, h * ss), Image.LANCZOS)
            bw, bh = box(angle)
            canvas = Image.new('L', (bw * ss, bh * ss), 0)
            canvas.paste(ink, ((canvas.width - ink.width) // 2, (canvas.height - ink.height) // 2))
            turned = canvas.rotate(-angle, resample=Image.BICUBIC)

            alpha = np.asarray(turned.resize((bw * SCALE, bh * SCALE), Image.LANCZOS)).astype(np.float64) / 255
            alpha = 1 - (1 - np.clip(alpha, 0, 1)) ** INK_GAIN
            alpha = np.where(alpha < 0.02, 0, alpha)
            a8 = Image.fromarray((alpha * 255 + 0.5).astype(np.uint8))
            image = Image.merge('LA', (Image.new('L', a8.size, 0x14), a8))
            path = os.path.join(out, f'HolstPlanets-p{number}.png')
            image.save(path, optimize=True)
            print(f'{os.path.normpath(path)}: {bw}x{bh} DIPs, {os.path.getsize(path) // 1024} KB')


if __name__ == '__main__':
    main()
