# Usage: python -I make_icons.py <chrome.exe> <out folder>
# Draws each shape in icons.json as loose ink strokes (Better Maps' toolbar style) and photographs it at 64x64
# with a transparent background using headless Chrome. Writes <id>.png plus the .png.meta.json the game reads.
import json, os, subprocess, sys, tempfile
here = os.path.dirname(os.path.abspath(__file__))
chrome, out = sys.argv[1], os.path.abspath(sys.argv[2])
os.makedirs(out, exist_ok=True)
page = ('<!DOCTYPE html><html><body style="margin:0;background:transparent"><svg width="64" height="64" viewBox="0 0 24 24" '
        'fill="none" stroke="rgb(214,190,138)" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><defs>'
        '<filter id="ink" x="-10%" y="-10%" width="120%" height="120%"><feTurbulence type="fractalNoise" baseFrequency=".18" '
        'numOctaves="2" seed="4"/><feDisplacementMap in="SourceGraphic" scale=".9"/></filter></defs><g filter="url(#ink)">{}</g>'
        '</svg></body></html>')
meta = '{\n  "generateMipmap": true,\n  "mipmapCount": -1,\n  "ignoreMipmapLimits": true,\n  "textureFormat": "RGB32"\n}\n'
icons = json.load(open(os.path.join(here, 'icons.json'), encoding='utf-8'))
with tempfile.TemporaryDirectory() as tmp:
    for name, shape in icons.items():
        html = os.path.join(tmp, name + '.html')
        open(html, 'w', encoding='utf-8').write(page.format(shape))
        png = os.path.join(out, name + '.png')
        subprocess.run([chrome, '--headless=new', '--disable-gpu', '--hide-scrollbars', '--force-device-scale-factor=1',
                        '--default-background-color=00000000', '--window-size=64,64', '--screenshot=' + png,
                        '--user-data-dir=' + os.path.join(tmp, 'profile'), 'file:///' + html.replace('\\', '/')],
                       check=True, capture_output=True, timeout=60)
        open(png + '.meta.json', 'w', encoding='utf-8', newline='\n').write(meta)
        print(name, os.path.getsize(png))
