#!/usr/bin/env python3
"""Make the Android 12+ splash icon: the launcher icon with a light wordmark (#1033).

From Android 12, the system splash draws an icon on the theme's dark window colour.
Without a splash icon in the theme, it draws the launcher icon foreground, which has
near-black "DAQIFI" lettering for its white launcher ground. On the splash that ground
is not drawn, so the lettering is almost invisible. The theme in values-v31 uses this
icon instead.

The icon is the launcher icon from daqifi-design-tokens with one change: the logo is the
reverse lockup (logo-primary-dark.png, white lettering) in place of the positive lockup.
The wave band, its shadow and the logo position do not change. The script:

  1. Places the positive logo exactly as launcher() in assets/app-icons/src/generate.py
     does, and makes sure that this gives back the committed master pixel for pixel.
     If generate.py changes, this step fails, and this script must change with it.
  2. Clears the logo area of the master (no other ink is in it) and puts the reverse
     logo in the same place.
  3. Writes one PNG per density. The splash draws the 108 dp foreground canvas at 288 dp,
     so each PNG is 288 dp, to be sharp on the splash.

Needs Pillow, like generate.py.

Usage:
    python3 tools/logo/make_android_splash_icon.py DESIGN_TOKENS_CHECKOUT
"""
import os
import sys

from PIL import Image

S = 1024  # the master size in generate.py
DENSITIES = {'mdpi': 1, 'hdpi': 1.5, 'xhdpi': 2, 'xxhdpi': 3, 'xxxhdpi': 4}
SPLASH_DP = 288
RES = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                   '..', '..', 'Daqifi.Avalonia.Android', 'Resources')


def trim(im):
    return im.crop(im.split()[-1].getbbox())


def place_logo(path, logo_w=0.56, logo_cy=0.42):
    """The logo layer of launcher() in generate.py: no tagline, same size, same place."""
    logo = trim(Image.open(path).convert('RGBA'))
    logo = trim(logo.crop((0, 0, logo.width, int(logo.height * 771 / 1082))))
    layer = Image.new('RGBA', (S, S), (0, 0, 0, 0))
    lw = int(S * logo_w)
    lh = int(logo.height * lw / logo.width)
    layer.alpha_composite(logo.resize((lw, lh), Image.LANCZOS),
                          ((S - lw) // 2, int(S * logo_cy) - lh // 2))
    return layer


def main(argv):
    if len(argv) != 2:
        sys.exit(__doc__)
    tokens = argv[1]
    master = Image.open(os.path.join(
        tokens, 'assets', 'app-icons', 'master', 'app-icon-transparent-1024.png')).convert('RGBA')
    positive = place_logo(os.path.join(tokens, 'assets', 'logos', 'logo-primary-light.png'))
    reverse = place_logo(os.path.join(tokens, 'assets', 'logos', 'logo-primary-dark.png'))

    box = positive.split()[-1].getbbox()
    if reverse.split()[-1].getbbox() != box:
        sys.exit('the reverse logo does not have the same shape as the positive logo')

    without_logo = master.copy()
    without_logo.paste((0, 0, 0, 0), box)
    rebuilt = without_logo.copy()
    rebuilt.alpha_composite(positive)
    # Compare the bytes: getbbox() on an RGBA image sees only the alpha channel, so it misses
    # a change of colour at the same opacity.
    if rebuilt.tobytes() != master.tobytes():
        sys.exit('the positive logo does not give back the master: generate.py changed, '
                 'or other ink is in the logo area')

    splash = without_logo
    splash.alpha_composite(reverse)
    for density, scale in DENSITIES.items():
        size = round(SPLASH_DP * scale)
        path = os.path.join(RES, f'drawable-{density}', 'splash_icon.png')
        os.makedirs(os.path.dirname(path), exist_ok=True)
        splash.resize((size, size), Image.LANCZOS).save(path, optimize=True)
        print(f'wrote {os.path.normpath(path)} ({size}x{size})')


if __name__ == '__main__':
    main(sys.argv)
